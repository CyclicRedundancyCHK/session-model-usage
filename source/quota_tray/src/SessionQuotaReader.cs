using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexQuotaTray
{
    internal sealed class SessionQuotaReader
    {
        private const int MaximumFilesToInspect = 24;
        private const int MaximumQuotaFallbackFiles = 300;
        private const int TailBytes = 768 * 1024;
        private static readonly object QuotaProcessStartLock = new object();
        private readonly string _codexHome;
        private readonly Func<bool> _processDetector;
        private readonly string _liveQuotaHistoryPath;
        private List<QuotaUsageSample> _quotaHistoryCache;
        private List<QuotaUsageSample> _liveQuotaHistory;
        private DateTimeOffset _quotaCacheExpiresAt;

        public SessionQuotaReader()
            : this(ResolveCodexHome(), IsCodexProcessRunning)
        {
        }

        internal SessionQuotaReader(string codexHome, Func<bool> processDetector)
        {
            _codexHome = codexHome;
            _processDetector = processDetector;
            _liveQuotaHistoryPath = CompanionPaths.MigratedPath("quota-history-v1.tsv");
        }

        public QuotaReadResult ReadLatest()
        {
            var result = new QuotaReadResult
            {
                IsCodexRunning = _processDetector()
            };

            try
            {
                // The request reader includes compressed and archived sessions.
                // Account lookup and its limited fallback must not gate the chart.
                CompanionBridge.ApplyActivity(result);
                var sessionsPath = Path.Combine(_codexHome, "sessions");
                var files = Directory.Exists(sessionsPath) ? new DirectoryInfo(sessionsPath)
                    .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .Take(MaximumFilesToInspect) : Enumerable.Empty<FileInfo>();

                var liveSnapshot = result.IsCodexRunning ? ReadLatestFromAppServer() : null;
                QuotaSnapshot latest = liveSnapshot;
                if (latest == null)
                {
                    foreach (var file in files)
                    {
                        var candidate = ReadLatestFromFile(file.FullName);
                        if (candidate != null && (latest == null || candidate.CapturedAt > latest.CapturedAt))
                        {
                            latest = candidate;
                        }
                    }
                }


                result.Snapshot = latest;
                result.IsLiveQuota = liveSnapshot != null;
                if (Directory.Exists(sessionsPath)) ReadFallbackQuotaHistory(sessionsPath);

                if (liveSnapshot != null) RecordLiveQuotaSnapshot(liveSnapshot);
                result.QuotaHistory = GetCombinedQuotaHistory();
                if (latest == null)
                {
                    result.Error = "Codex 尚未写入可用的额度快照";
                }
            }
            catch (UnauthorizedAccessException)
            {
                result.Error = "无法读取 Codex 本地会话，请检查文件权限";
            }
            catch (IOException)
            {
                result.Error = "Codex 正在写入会话，稍后会自动重试";
            }
            catch (Exception)
            {
                result.Error = "读取额度时出现未知错误";
            }

            return result;
        }

        private List<QuotaUsageSample> GetCombinedQuotaHistory()
        {
            EnsureLiveQuotaHistoryLoaded();
            return MergeQuotaHistory(_liveQuotaHistory, _quotaHistoryCache ?? new List<QuotaUsageSample>(),
                DateTimeOffset.Now.AddDays(-31));
        }

        internal static List<QuotaUsageSample> MergeQuotaHistory(IEnumerable<QuotaUsageSample> live,
            IEnumerable<QuotaUsageSample> fallback, DateTimeOffset cutoff)
        {
            // A session can repeat an earlier balance after the account has
            // already dropped. Interleaving the two counts the same drop twice.
            // Fill only gaps outside the five-minute live sampling interval.
            var merged = live.Where(item => item.CapturedAt >= cutoff).ToList();
            var recorded = merged.GroupBy(item => new { item.WindowKey, item.WindowMinutes })
                .ToDictionary(group => group.Key, group => group.Select(s => s.CapturedAt).OrderBy(t => t).ToList());
            var interval = TimeSpan.FromMinutes(5);
            foreach (var item in fallback.Where(item => item.CapturedAt >= cutoff))
            {
                List<DateTimeOffset> times;
                if (recorded.TryGetValue(new { item.WindowKey, item.WindowMinutes }, out times))
                {
                    var index = times.BinarySearch(item.CapturedAt);
                    if (index >= 0) continue;
                    index = ~index;
                    if ((index > 0 && item.CapturedAt - times[index - 1] <= interval) ||
                        (index < times.Count && times[index] - item.CapturedAt <= interval)) continue;
                }
                merged.Add(item);
            }
            return merged
                .GroupBy(item => new { item.CapturedAt, item.WindowKey, item.WindowMinutes })
                .Select(group => group.Last())
                .OrderBy(item => item.CapturedAt)
                .ToList();
        }

        private void RecordLiveQuotaSnapshot(QuotaSnapshot snapshot)
        {
            EnsureLiveQuotaHistoryLoaded();
            foreach (var window in snapshot.Windows)
            {
                var sample = new QuotaUsageSample
                {
                    CapturedAt = snapshot.CapturedAt,
                    WindowKey = window.Key,
                    WindowKind = window.Kind,
                    WindowMinutes = window.WindowMinutes,
                    RemainingPercent = window.RemainingPercent,
                    ResetsAt = window.ResetsAt
                };
                var previous = _liveQuotaHistory.LastOrDefault(item =>
                    string.Equals(item.WindowKey, sample.WindowKey, StringComparison.OrdinalIgnoreCase) &&
                    item.WindowMinutes == sample.WindowMinutes);
                if (!ShouldRecordQuotaSample(previous, sample)) continue;

                _liveQuotaHistory.Add(sample);
                try
                {
                    var directory = Path.GetDirectoryName(_liveQuotaHistoryPath);
                    if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                    File.AppendAllText(_liveQuotaHistoryPath, SerializeQuotaHistoryLine(sample) + Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                }
            }
        }

        private void EnsureLiveQuotaHistoryLoaded()
        {
            if (_liveQuotaHistory != null) return;
            _liveQuotaHistory = new List<QuotaUsageSample>();
            try
            {
                if (!File.Exists(_liveQuotaHistoryPath)) return;
                var cutoff = DateTimeOffset.Now.AddDays(-31);
                foreach (var line in File.ReadLines(_liveQuotaHistoryPath, Encoding.UTF8))
                {
                    QuotaUsageSample sample;
                    if (TryParseQuotaHistoryLine(line, out sample) && sample.CapturedAt >= cutoff)
                        _liveQuotaHistory.Add(sample);
                }
                _liveQuotaHistory = _liveQuotaHistory.OrderBy(item => item.CapturedAt).ToList();
            }
            catch
            {
                _liveQuotaHistory.Clear();
            }
        }

        internal static bool ShouldRecordQuotaSample(QuotaUsageSample previous, QuotaUsageSample current)
        {
            if (current == null) return false;
            if (previous == null) return true;
            if (previous.RemainingPercent != current.RemainingPercent) return true;
            if (previous.ResetsAt != current.ResetsAt) return true;
            return current.CapturedAt - previous.CapturedAt >= TimeSpan.FromMinutes(5);
        }

        internal static string SerializeQuotaHistoryLine(QuotaUsageSample sample)
        {
            var reset = sample.ResetsAt.HasValue ? sample.ResetsAt.Value.ToUnixTimeSeconds() : 0;
            return string.Join("\t", new[]
            {
                sample.CapturedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                sample.WindowKey ?? "",
                ((int)sample.WindowKind).ToString(CultureInfo.InvariantCulture),
                sample.WindowMinutes.ToString(CultureInfo.InvariantCulture),
                sample.RemainingPercent.ToString(CultureInfo.InvariantCulture),
                reset.ToString(CultureInfo.InvariantCulture)
            });
        }

        internal static bool TryParseQuotaHistoryLine(string line, out QuotaUsageSample sample)
        {
            sample = null;
            if (string.IsNullOrWhiteSpace(line)) return false;
            var parts = line.Split('\t');
            long capturedAt;
            int kind;
            int minutes;
            int remaining;
            long resetsAt;
            if (parts.Length != 6 ||
                !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out capturedAt) ||
                !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out kind) ||
                !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) ||
                !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out remaining) ||
                !long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out resetsAt) ||
                capturedAt <= 0 || minutes <= 0 || remaining < 0 || remaining > 100 ||
                !Enum.IsDefined(typeof(QuotaWindowKind), kind)) return false;

            sample = new QuotaUsageSample
            {
                CapturedAt = DateTimeOffset.FromUnixTimeSeconds(capturedAt),
                WindowKey = parts[1],
                WindowKind = (QuotaWindowKind)kind,
                WindowMinutes = minutes,
                RemainingPercent = remaining,
                ResetsAt = resetsAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(resetsAt) : (DateTimeOffset?)null
            };
            return true;
        }

        private void ReadFallbackQuotaHistory(string sessionsPath)
        {
            var now = DateTimeOffset.Now;
            if (_quotaHistoryCache != null && now < _quotaCacheExpiresAt) return;

            var cutoffUtc = DateTime.UtcNow.AddDays(-31);
            var quotaHistory = new List<QuotaUsageSample>();
            var files = new DirectoryInfo(sessionsPath)
                .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .Where(file => file.LastWriteTimeUtc >= cutoffUtc)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Take(MaximumQuotaFallbackFiles);

            foreach (var file in files)
            {
                try
                {
                    foreach (var line in ReadTailLines(file.FullName))
                    {
                        QuotaSnapshot quotaSnapshot;
                        if (TryParseTokenCountLine(line, out quotaSnapshot))
                        {
                            foreach (var window in quotaSnapshot.Windows)
                            {
                                quotaHistory.Add(new QuotaUsageSample
                                {
                                    CapturedAt = quotaSnapshot.CapturedAt,
                                    WindowKey = window.Key,
                                    WindowKind = window.Kind,
                                    WindowMinutes = window.WindowMinutes,
                                    RemainingPercent = window.RemainingPercent,
                                    ResetsAt = window.ResetsAt
                                });
                            }
                        }
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            quotaHistory = quotaHistory
                .GroupBy(item => new { item.CapturedAt, item.WindowKey, item.WindowMinutes })
                .Select(group => group.Last())
                .OrderBy(item => item.CapturedAt)
                .ToList();
            _quotaHistoryCache = quotaHistory;
            _quotaCacheExpiresAt = now.AddMinutes(5);
        }

        private static string ResolveCodexHome()
        {
            var configured = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return configured;
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        private static bool IsCodexProcessRunning()
        {
            return CompanionBridge.DesktopRunning() ?? (HasProcess("ChatGPT") || HasProcess("codex"));
        }

        private static bool HasProcess(string name)
        {
            Process[] processes = null;
            try
            {
                processes = Process.GetProcessesByName(name);
                return processes.Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (processes != null)
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }
            }
        }

        private QuotaSnapshot ReadLatestFromAppServer()
        {
            try
            {
                var executable = ResolveCodexExecutable();
                if (string.IsNullOrWhiteSpace(executable)) return null;

                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = executable,
                        // A short-lived quota client must not join the desktop's
                        // shared daemon or participate in its pending requests.
                        Arguments = "app-server --stdio --disable daemon_auto_start",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = new UTF8Encoding(false),
                        StandardErrorEncoding = new UTF8Encoding(false)
                    };
                    if (!StartQuotaProcess(process)) return null;
                    StreamWriter input = null;
                    try
                    {
                        process.StandardError.ReadToEndAsync();
                        // Framework defaults inherit the console encoding, whose
                        // UTF-8 preamble is not a valid JSON-RPC message prefix.
                        input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                        input.WriteLine("{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex-session-usage\",\"version\":\"0.2.0\"},\"capabilities\":{}}}");
                        if (ReadAppServerResponse(process, 1, 2500) == null) return null;

                        input.WriteLine("{\"method\":\"initialized\"}");
                        input.WriteLine("{\"id\":2,\"method\":\"account/rateLimits/read\",\"params\":{\"excludeResetCreditDetails\":true,\"supportsLunaReserve\":true}}");
                        // An isolated server also performs its own account setup.
                        var response = ReadAppServerResponse(process, 2, 10000);
                        if (response != null && response.IndexOf("\"error\"", StringComparison.Ordinal) >= 0)
                        {
                            input.WriteLine("{\"id\":3,\"method\":\"account/rateLimits/read\",\"params\":{}}");
                            response = ReadAppServerResponse(process, 3, 4000);
                        }
                        QuotaSnapshot snapshot;
                        return TryParseAppServerRateLimitsResponse(response, out snapshot) ? snapshot : null;
                    }
                    finally
                    {
                        try { if (input != null) input.Close(); else process.StandardInput.Close(); }
                        catch { }
                        try
                        {
                            if (!process.WaitForExit(300)) process.Kill();
                        }
                        catch { }
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static bool StartQuotaProcess(Process process)
        {
            // Framework writes the inherited stdin preamble during Start(),
            // before a replacement writer can use the underlying pipe.
            lock (QuotaProcessStartLock)
            {
                var previous = Console.InputEncoding;
                if (previous.GetPreamble().Length == 0) return process.Start();
                try
                {
                    Console.InputEncoding = new UTF8Encoding(false);
                    return process.Start();
                }
                finally { Console.InputEncoding = previous; }
            }
        }

        private static string ReadAppServerResponse(Process process, long expectedId, int timeoutMilliseconds)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
            while (!process.HasExited)
            {
                var remaining = (int)Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (remaining <= 1) return null;

                var read = process.StandardOutput.ReadLineAsync();
                if (!read.Wait(remaining)) return null;
                var line = read.Result;
                if (line == null) return null;

                if (IsAppServerResponse(line, expectedId)) return line;
            }

            return null;
        }

        internal static bool IsAppServerResponse(string line, long expectedId)
        {
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = serializer.DeserializeObject(line) as Dictionary<string, object>;
                // Incoming requests have their own IDs and can collide with ours.
                // Notifications and requests must never complete a quota read.
                if (root == null || root.ContainsKey("method") ||
                    root.ContainsKey("result") == root.ContainsKey("error")) return false;
                long id;
                return TryLong(Get(root, "id"), out id) && id == expectedId;
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveCodexExecutable()
        {
            var configured = Environment.GetEnvironmentVariable("SESSION_USAGE_QUOTA_CLI");
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured) && File.Exists(configured)) return configured;
            Process[] processes = null;
            try
            {
                processes = Process.GetProcessesByName("codex");
                foreach (var process in processes)
                {
                    try
                    {
                        var path = process.MainModule == null ? null : process.MainModule.FileName;
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) &&
                            !(Directory.Exists(Path.Combine(Path.GetDirectoryName(path), "resources")))) return path;
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (processes != null)
                {
                    foreach (var process in processes) process.Dispose();
                }
            }

            try
            {
                var binRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
                if (Directory.Exists(binRoot))
                {
                    var candidate = new DirectoryInfo(binRoot)
                        .EnumerateFiles("codex.exe", SearchOption.AllDirectories)
                        .OrderByDescending(file => file.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (candidate != null) return candidate.FullName;
                }
            }
            catch
            {
            }

            return null;
        }

        internal static string TryReadPlanTypeFromIdToken(string idToken)
        {
            if (string.IsNullOrWhiteSpace(idToken)) return null;

            try
            {
                var parts = idToken.Split('.');
                if (parts.Length < 2) return null;

                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                var remainder = payload.Length % 4;
                if (remainder == 1) return null;
                if (remainder > 0) payload = payload.PadRight(payload.Length + 4 - remainder, '=');

                var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var claims = serializer.DeserializeObject(json) as Dictionary<string, object>;
                var authClaims = AsDictionary(Get(claims, "https://api.openai.com/auth"));
                return AsString(Get(authClaims, "chatgpt_plan_type", "chatgptPlanType"));
            }
            catch
            {
                return null;
            }
        }

        private static QuotaSnapshot ReadLatestFromFile(string path)
        {
            QuotaSnapshot latest = null;
            foreach (var line in ReadTailLines(path))
            {
                QuotaSnapshot candidate;
                if (TryParseTokenCountLine(line, out candidate) &&
                    (latest == null || candidate.CapturedAt > latest.CapturedAt))
                {
                    latest = candidate;
                }
            }

            return latest;
        }

        private static IEnumerable<string> ReadTailLines(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var offset = Math.Max(0, stream.Length - TailBytes);
                stream.Seek(offset, SeekOrigin.Begin);

                using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, false))
                {
                    if (offset > 0)
                    {
                        reader.ReadLine();
                    }

                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        yield return line;
                    }
                }
            }
        }

        internal static bool TryParseTokenCountLine(string line, out QuotaSnapshot snapshot)
        {
            snapshot = null;
            if (string.IsNullOrWhiteSpace(line) || line.IndexOf("token_count", StringComparison.Ordinal) < 0)
            {
                return false;
            }

            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = serializer.DeserializeObject(line) as Dictionary<string, object>;
                if (root == null || !StringEquals(Get(root, "type"), "event_msg"))
                {
                    return false;
                }

                var payload = AsDictionary(Get(root, "payload"));
                if (payload == null || !StringEquals(Get(payload, "type"), "token_count"))
                {
                    return false;
                }

                var rateLimits = AsDictionary(Get(payload, "rate_limits", "rateLimits"));
                if (rateLimits == null)
                {
                    return false;
                }

                var parsed = new QuotaSnapshot
                {
                    CapturedAt = ParseTimestamp(Get(root, "timestamp")),
                    LimitId = AsString(Get(rateLimits, "limit_id", "limitId")) ?? "codex",
                    PlanType = AsString(Get(rateLimits, "plan_type", "planType"))
                };

                var buckets = AsDictionary(Get(rateLimits, "rate_limits_by_limit_id", "rateLimitsByLimitId"));
                var rootIsReserve = IsReserveBucket(parsed.LimitId, rateLimits);
                if (!rootIsReserve && (AsDictionary(Get(rateLimits, "primary")) != null || AsDictionary(Get(rateLimits, "secondary")) != null))
                {
                    AddBucket(parsed, rateLimits, parsed.LimitId);
                }
                else if (buckets != null && buckets.Count > 0)
                {
                    object ordinary;
                    if (!buckets.TryGetValue(parsed.LimitId, out ordinary)) buckets.TryGetValue("codex", out ordinary);
                    AddBucket(parsed, AsDictionary(ordinary), parsed.LimitId);
                }
                else if (!rootIsReserve)
                {
                    AddBucket(parsed, rateLimits, parsed.LimitId);
                }

                AddReserveFromBuckets(parsed, buckets);
                if (rootIsReserve) SetReserveBucket(parsed, rateLimits, parsed.LimitId);

                if (parsed.Windows.Count == 0)
                {
                    return false;
                }

                snapshot = parsed;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryParseAppServerRateLimitsResponse(string line, out QuotaSnapshot snapshot)
        {
            snapshot = null;
            if (string.IsNullOrWhiteSpace(line)) return false;

            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = serializer.DeserializeObject(line) as Dictionary<string, object>;
                var result = AsDictionary(Get(root, "result"));
                var buckets = AsDictionary(Get(result, "rateLimitsByLimitId", "rate_limits_by_limit_id"));
                var rateLimits = AsDictionary(Get(result, "rateLimits", "rate_limits"));
                if (rateLimits == null)
                {
                    object ordinary;
                    if (buckets == null || !buckets.TryGetValue("codex", out ordinary)) return false;
                    rateLimits = AsDictionary(ordinary);
                }
                if (rateLimits == null) return false;

                var parsed = new QuotaSnapshot
                {
                    CapturedAt = DateTimeOffset.Now,
                    LimitId = AsString(Get(rateLimits, "limitId", "limit_id")) ?? "codex",
                    PlanType = AsString(Get(rateLimits, "planType", "plan_type"))
                };
                bool ordinaryUsageAllowed;
                if (TryBool(Get(result, "ordinaryUsageAllowed", "ordinary_usage_allowed"), out ordinaryUsageAllowed))
                    parsed.OrdinaryUsageAllowed = ordinaryUsageAllowed;
                AddBucket(parsed, rateLimits, parsed.LimitId);
                AddReserveFromBuckets(parsed, buckets);
                if (parsed.Windows.Count == 0) return false;

                snapshot = parsed;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryParseTokenUsageLine(string line, out TokenActivitySample usage)
        {
            usage = null;
            if (string.IsNullOrWhiteSpace(line) || line.IndexOf("token_count", StringComparison.Ordinal) < 0)
            {
                return false;
            }

            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = serializer.DeserializeObject(line) as Dictionary<string, object>;
                if (root == null || !StringEquals(Get(root, "type"), "event_msg"))
                {
                    return false;
                }

                var payload = AsDictionary(Get(root, "payload"));
                if (payload == null || !StringEquals(Get(payload, "type"), "token_count"))
                {
                    return false;
                }

                var info = AsDictionary(Get(payload, "info"));
                var totalUsage = AsDictionary(Get(info, "total_token_usage", "totalTokenUsage"));
                long totalTokens;
                if (!TryLong(Get(totalUsage, "total_tokens", "totalTokens"), out totalTokens) || totalTokens < 0)
                {
                    return false;
                }

                var capturedAt = ParseTimestamp(Get(root, "timestamp"));
                if (capturedAt == DateTimeOffset.MinValue)
                {
                    return false;
                }

                usage = new TokenActivitySample
                {
                    CapturedAt = capturedAt,
                    Tokens = totalTokens
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void AddBucket(QuotaSnapshot snapshot, Dictionary<string, object> bucket, string fallbackName)
        {
            if (bucket == null)
            {
                return;
            }

            var bucketName = AsString(Get(bucket, "limit_name", "limitName"));
            if (string.IsNullOrWhiteSpace(bucketName))
            {
                bucketName = fallbackName;
            }

            AddWindow(snapshot, AsDictionary(Get(bucket, "primary")), bucketName, false);
            AddWindow(snapshot, AsDictionary(Get(bucket, "secondary")), bucketName, true);
        }

        private static bool IsReserveBucket(string key, Dictionary<string, object> bucket)
        {
            var name = AsString(Get(bucket, "limit_name", "limitName"));
            return string.Equals(key, "base_model_inference", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "gpt-reserve", StringComparison.OrdinalIgnoreCase);
        }

        private static void AddReserveFromBuckets(QuotaSnapshot snapshot, Dictionary<string, object> buckets)
        {
            if (buckets == null) return;
            object reserve;
            if (buckets.TryGetValue("base_model_inference", out reserve))
            {
                SetReserveBucket(snapshot, AsDictionary(reserve), "gpt-reserve");
                return;
            }

            foreach (var pair in buckets)
            {
                var bucket = AsDictionary(pair.Value);
                if (!IsReserveBucket(pair.Key, bucket)) continue;
                SetReserveBucket(snapshot, bucket, "gpt-reserve");
                return;
            }
        }

        private static void SetReserveBucket(QuotaSnapshot snapshot, Dictionary<string, object> bucket, string fallbackName)
        {
            if (bucket == null) return;
            var holder = new QuotaSnapshot();
            AddBucket(holder, bucket, fallbackName);
            var reserve = holder.Windows.OrderByDescending(window => window.WindowMinutes).FirstOrDefault();
            if (reserve == null) return;
            reserve.Name = "gpt-reserve · 备用额度";
            reserve.Key = "gpt-reserve:" + reserve.WindowMinutes.ToString(CultureInfo.InvariantCulture);
            snapshot.ReserveWindow = reserve;
        }

        private static void AddWindow(
            QuotaSnapshot snapshot,
            Dictionary<string, object> source,
            string bucketName,
            bool secondary)
        {
            if (source == null)
            {
                return;
            }

            double usedPercent;
            if (!TryDouble(Get(source, "used_percent", "usedPercent"), out usedPercent))
            {
                return;
            }

            int windowMinutes;
            TryInt(Get(source, "window_minutes", "windowDurationMins"), out windowMinutes);

            long resetsAt;
            DateTimeOffset? resetTime = null;
            if (TryLong(Get(source, "resets_at", "resetsAt"), out resetsAt) && resetsAt > 0)
            {
                resetTime = DateTimeOffset.FromUnixTimeSeconds(resetsAt);
            }

            snapshot.Windows.Add(new QuotaWindow
            {
                Name = BuildWindowName(bucketName, windowMinutes, secondary),
                Key = (string.IsNullOrWhiteSpace(bucketName) ? "codex" : bucketName.Trim().ToLowerInvariant()) + ":" + windowMinutes,
                Kind = ClassifyWindow(windowMinutes),
                UsedPercent = usedPercent,
                WindowMinutes = windowMinutes,
                ResetsAt = resetTime
            });
        }

        private static string BuildWindowName(string bucketName, int minutes, bool secondary)
        {
            string windowName;
            if (minutes == 300)
            {
                windowName = "5小时额度";
            }
            else if (minutes >= 10080)
            {
                windowName = "每周额度";
            }
            else if (minutes >= 1440)
            {
                windowName = "长期额度";
            }
            else if (minutes > 0)
            {
                windowName = "短期额度";
            }
            else
            {
                windowName = secondary ? "次要额度" : "主要额度";
            }

            if (!string.IsNullOrWhiteSpace(bucketName) &&
                !string.Equals(bucketName, "codex", StringComparison.OrdinalIgnoreCase))
            {
                return bucketName + " · " + windowName;
            }

            return windowName;
        }

        internal static QuotaWindowKind ClassifyWindow(int minutes)
        {
            if (minutes == 300) return QuotaWindowKind.FiveHour;
            if (minutes == 10080) return QuotaWindowKind.Weekly;
            return QuotaWindowKind.Other;
        }

        private static object Get(Dictionary<string, object> source, params string[] keys)
        {
            if (source == null)
            {
                return null;
            }

            foreach (var key in keys)
            {
                object value;
                if (source.TryGetValue(key, out value))
                {
                    return value;
                }
            }

            return null;
        }

        private static Dictionary<string, object> AsDictionary(object value)
        {
            return value as Dictionary<string, object>;
        }

        private static string AsString(object value)
        {
            return value == null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static bool StringEquals(object value, string expected)
        {
            return string.Equals(AsString(value), expected, StringComparison.Ordinal);
        }

        private static DateTimeOffset ParseTimestamp(object value)
        {
            DateTimeOffset parsed;
            if (DateTimeOffset.TryParse(AsString(value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed))
            {
                return parsed;
            }

            return DateTimeOffset.MinValue;
        }

        private static bool TryDouble(object value, out double parsed)
        {
            return double.TryParse(AsString(value), NumberStyles.Any, CultureInfo.InvariantCulture, out parsed);
        }

        private static bool TryInt(object value, out int parsed)
        {
            return int.TryParse(AsString(value), NumberStyles.Any, CultureInfo.InvariantCulture, out parsed);
        }

        private static bool TryLong(object value, out long parsed)
        {
            return long.TryParse(AsString(value), NumberStyles.Any, CultureInfo.InvariantCulture, out parsed);
        }

        private static bool TryBool(object value, out bool parsed)
        {
            return bool.TryParse(AsString(value), out parsed);
        }
    }
}
