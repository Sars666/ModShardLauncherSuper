using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MslWorkbench
{
    public sealed class LogSnapshot
    {
        public string FilePath;
        public string FileName;
        public long FileBytes;
        public bool WasTruncatedInView;
        public string RawText;
        public string SummaryText;
        public bool SummaryWasReset;
        public List<string> NewSummaryLines;
    }

    public sealed class LogStore
    {
        private const int LiveViewLimitBytes = 2 * 1024 * 1024;
        private const int MaxSummaryLines = 2000;

        private static readonly Regex Header = new Regex(
            @"^\d{4}-\d{2}-\d{2} (?<time>\d{2}:\d{2}:\d{2})\.\d{3} [+-]\d{2}:\d{2} \[(?<level>[A-Z]{3})\] (?<message>.*)$",
            RegexOptions.Compiled);

        private static readonly string[] MilestonePrefixes =
        {
            "Launching msl",
            "Successfully load:",
            "已自动备份原版底包",
            "预热反编译引擎",
            "开始应用 ",
            "已应用 ",
            "Patching lasts",
            "Successfully patch vanilla",
            "Failed patching",
            "Opening save dialog",
            "Save dialog closed",
            "Writing patched game data",
            "文件写出成功",
            "Successfully saving the loot table",
            "Successfully saving the reference table",
            "Saved cancelled.",
            "Cannot read the mod",
            "补丁已完成",
            "补丁失败",
            "用户已取消",
            "[Validator]",
            "[Cache]",
            "[L2]",
            "[L3]",
            "L3 "
        };

        private readonly object _gate = new object();
        private readonly string _logDirectory;
        private string _lastPath;
        private long _lastLength = -1;
        private long _readOffset;
        private string _pendingLineFragment = "";
        private bool _summaryShowContinuation;
        private Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();
        private readonly Queue<string> _summaryLines = new Queue<string>(256);
        private LogSnapshot _cached;

        public string LogDirectory => _logDirectory;

        public LogStore(string logDirectory)
        {
            _logDirectory = Path.GetFullPath(logDirectory);
        }

        public string GetLatestLogFilePath()
        {
            try
            {
                if (!Directory.Exists(_logDirectory)) return _logDirectory;
                var file = new DirectoryInfo(_logDirectory).GetFiles("log_*.txt")
                    .OrderByDescending(x => x.LastWriteTimeUtc)
                    .FirstOrDefault();
                return file != null ? file.FullName : _logDirectory;
            }
            catch
            {
                return _logDirectory;
            }
        }

        public LogSnapshot TryRefresh(bool needFullRawText, out bool changed, out string statusText)
        {
            lock (_gate)
            {
                changed = false;
                statusText = "";
                try
                {
                    if (!Directory.Exists(_logDirectory))
                    {
                        statusText = Loc.Get("log_wait_dir");
                        return _cached;
                    }
                    var file = new DirectoryInfo(_logDirectory).GetFiles("log_*.txt")
                        .OrderByDescending(x => x.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (file == null)
                    {
                        statusText = Loc.Get("log_wait_file");
                        return _cached;
                    }

                    long actualLength;
                    bool fileSwitched = !string.Equals(file.FullName, _lastPath, StringComparison.OrdinalIgnoreCase);

                    using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        actualLength = stream.Length;
                        statusText = Loc.Fmt("log_disk_hint", file.Name, actualLength / 1024.0);

                        bool sameSize = !fileSwitched && _cached != null && actualLength == _lastLength;
                        if (sameSize && (!needFullRawText || _cached.RawText != null))
                        {
                            return _cached;
                        }

                        bool summaryReset = false;
                        if (fileSwitched || actualLength < _readOffset)
                        {
                            _readOffset = 0;
                            _pendingLineFragment = "";
                            _summaryShowContinuation = false;
                            _utf8Decoder = Encoding.UTF8.GetDecoder();
                            _summaryLines.Clear();
                            summaryReset = true;
                        }

                        var newlyAddedLines = new List<string>();
                        if (actualLength > _readOffset)
                        {
                            stream.Seek(_readOffset, SeekOrigin.Begin);
                            int toRead = (int)Math.Min(actualLength - _readOffset, 4 * 1024 * 1024);
                            var buffer = new byte[toRead];
                            int read = stream.Read(buffer, 0, toRead);
                            if (read > 0)
                            {
                                _readOffset += read;
                                // Persistent UTF-8 Decoder preserves incomplete trailing multi-byte sequences across reads!
                                char[] charBuf = new char[Encoding.UTF8.GetMaxCharCount(read)];
                                int charsDecoded = _utf8Decoder.GetChars(buffer, 0, read, charBuf, 0, flush: false);
                                if (charsDecoded > 0)
                                {
                                    int startIdx = (charBuf[0] == '\uFEFF') ? 1 : 0;
                                    string delta = new string(charBuf, startIdx, charsDecoded - startIdx);
                                    AppendSummaryDelta(delta, newlyAddedLines, ref summaryReset);
                                }
                            }
                        }

                        string rawText = null;
                        bool truncated = false;
                        if (needFullRawText)
                        {
                            if (actualLength > LiveViewLimitBytes)
                            {
                                stream.Seek(-LiveViewLimitBytes, SeekOrigin.End);
                                truncated = true;
                            }
                            else
                            {
                                stream.Seek(0, SeekOrigin.Begin);
                            }
                            long offset = stream.Position;
                            using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true))
                            {
                                if (offset != 0) reader.ReadLine();
                                rawText = reader.ReadToEnd();
                            }
                            if (truncated)
                            {
                                rawText = Loc.Fmt("log_truncated_banner", file.FullName) + "\r\n" + rawText;
                            }
                        }

                        _lastPath = file.FullName;
                        _lastLength = actualLength;

                        // Only materialize SummaryText string when reset or requested; keep incremental delta for RichTextBox!
                        string fullSummary = _summaryLines.Count > 0 ? string.Join("\r\n", _summaryLines) : "";
                        _cached = new LogSnapshot
                        {
                            FilePath = file.FullName,
                            FileName = file.Name,
                            FileBytes = actualLength,
                            WasTruncatedInView = truncated,
                            RawText = rawText,
                            SummaryText = fullSummary,
                            SummaryWasReset = summaryReset,
                            NewSummaryLines = newlyAddedLines
                        };
                        changed = true;
                        return _cached;
                    }
                }
                catch (IOException)
                {
                    statusText = Loc.Get("log_busy_retry");
                    return _cached;
                }
                catch (UnauthorizedAccessException)
                {
                    statusText = Loc.Get("log_access_denied");
                    return _cached;
                }
            }
        }

        private void AppendSummaryDelta(string delta, List<string> newlyAddedLines, ref bool summaryReset)
        {
            if (string.IsNullOrEmpty(delta)) return;
            string combined = _pendingLineFragment + delta;
            int start = 0;
            for (int i = 0; i < combined.Length; i++)
            {
                if (combined[i] == '\n')
                {
                    int len = i - start;
                    if (len > 0 && combined[start + len - 1] == '\r') len--;
                    string formatted = FormatSummaryLine(combined.Substring(start, len));
                    if (formatted != null)
                    {
                        if (_summaryLines.Count >= MaxSummaryLines)
                        {
                            _summaryLines.Dequeue();
                            summaryReset = true;
                        }
                        _summaryLines.Enqueue(formatted);
                        newlyAddedLines.Add(formatted);
                    }
                    start = i + 1;
                }
            }
            _pendingLineFragment = start < combined.Length ? combined.Substring(start) : "";
        }

        private string FormatSummaryLine(string line)
        {
            var match = Header.Match(line);
            if (!match.Success)
            {
                if (_summaryShowContinuation && line.Length != 0)
                {
                    return "         " + line;
                }
                return null;
            }

            var level = match.Groups["level"].Value;
            var message = match.Groups["message"].Value;
            _summaryShowContinuation = (level == "ERR" || level == "FTL");

            if (message.StartsWith("Patching {Patching succeeded}", StringComparison.Ordinal)) return null;
            if (!_summaryShowContinuation && level != "WRN" && !IsMilestone(message)) return null;

            var prefix = _summaryShowContinuation ? "[错误] " : (level == "WRN" ? "[警告] " : "");
            return match.Groups["time"].Value + "  " + prefix + message;
        }

        public static string Summarize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var result = new StringBuilder();
            bool showContinuation = false;
            using (var reader = new StringReader(raw))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var match = Header.Match(line);
                    if (!match.Success)
                    {
                        if (showContinuation && line.Length != 0)
                        {
                            result.Append("         ").AppendLine(line);
                        }
                        continue;
                    }

                    var level = match.Groups["level"].Value;
                    var message = match.Groups["message"].Value;
                    showContinuation = (level == "ERR" || level == "FTL");

                    if (message.StartsWith("Patching {Patching succeeded}", StringComparison.Ordinal)) continue;
                    if (!showContinuation && level != "WRN" && !IsMilestone(message)) continue;

                    result.Append(match.Groups["time"].Value).Append("  ");
                    if (showContinuation) result.Append("[错误] ");
                    else if (level == "WRN") result.Append("[警告] ");
                    result.AppendLine(message);
                }
            }
            return result.ToString();
        }

        private static bool IsMilestone(string message)
        {
            for (int i = 0; i < MilestonePrefixes.Length; i++)
            {
                if (message.StartsWith(MilestonePrefixes[i], StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }
}
