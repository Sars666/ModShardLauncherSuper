using System;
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
    }

    public sealed class LogStore
    {
        private const int LiveViewLimitBytes = 2 * 1024 * 1024;

        private static readonly Regex Header = new Regex(
            @"^\d{4}-\d{2}-\d{2} (?<time>\d{2}:\d{2}:\d{2})\.\d{3} [+-]\d{2}:\d{2} \[(?<level>[A-Z]{3})\] (?<message>.*)$",
            RegexOptions.Compiled);

        private readonly string _logDirectory;
        private string _lastPath;
        private long _lastLength = -1;
        private long _readOffset;
        private string _pendingLineFragment = "";
        private bool _summaryShowContinuation;
        private readonly StringBuilder _summaryBuilder = new StringBuilder();
        private LogSnapshot _cached;

        public string LogDirectory
        {
            get { return _logDirectory; }
        }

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
            changed = false;
            statusText = "";
            try
            {
                if (!Directory.Exists(_logDirectory))
                {
                    statusText = "等待启动器创建日志目录。";
                    return _cached;
                }
                var file = new DirectoryInfo(_logDirectory).GetFiles("log_*.txt")
                    .OrderByDescending(x => x.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (file == null)
                {
                    statusText = "等待启动器写入日志。";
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

                    // Reset incremental state if switched to a new log file or file shrank.
                    if (fileSwitched || actualLength < _readOffset)
                    {
                        _readOffset = 0;
                        _pendingLineFragment = "";
                        _summaryShowContinuation = false;
                        _summaryBuilder.Clear();
                    }

                    // Incrementally read ONLY newly appended bytes for the summary view (eliminates repeated full-file GC/regex).
                    if (actualLength > _readOffset)
                    {
                        stream.Seek(_readOffset, SeekOrigin.Begin);
                        int toRead = (int)Math.Min(actualLength - _readOffset, 4 * 1024 * 1024);
                        var buffer = new byte[toRead];
                        int read = stream.Read(buffer, 0, toRead);
                        if (read > 0)
                        {
                            _readOffset += read;
                            string delta = Encoding.UTF8.GetString(buffer, 0, read);
                            if (delta.Length > 0 && delta[0] == '\uFEFF') delta = delta.Substring(1);
                            AppendSummaryDelta(delta);
                        }
                    }

                    // Only load full raw text when the user actually has "Full Log" open (or clicks Copy Full).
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
                        using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                        {
                            if (offset != 0) reader.ReadLine();
                            rawText = reader.ReadToEnd();
                        }
                        if (truncated)
                        {
                            rawText = "[提示：界面仅预览最近 2 MB，完整原始日志已原样保留在磁盘：" + file.FullName + "]\r\n" + rawText;
                        }
                    }

                    _lastPath = file.FullName;
                    _lastLength = actualLength;
                    _cached = new LogSnapshot
                    {
                        FilePath = file.FullName,
                        FileName = file.Name,
                        FileBytes = actualLength,
                        WasTruncatedInView = truncated,
                        RawText = rawText,
                        SummaryText = _summaryBuilder.ToString()
                    };
                    changed = true;
                    return _cached;
                }
            }
            catch (IOException)
            {
                statusText = "日志文件正在写入，稍后自动刷新...";
                return _cached;
            }
            catch (UnauthorizedAccessException)
            {
                statusText = "日志文件暂时无法访问。";
                return _cached;
            }
        }

        private void AppendSummaryDelta(string delta)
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
                    ProcessSummaryLine(combined.Substring(start, len));
                    start = i + 1;
                }
            }
            _pendingLineFragment = start < combined.Length ? combined.Substring(start) : "";
        }

        private void ProcessSummaryLine(string line)
        {
            var match = Header.Match(line);
            if (!match.Success)
            {
                if (_summaryShowContinuation && line.Length != 0)
                {
                    _summaryBuilder.Append("         ").AppendLine(line);
                }
                return;
            }

            var level = match.Groups["level"].Value;
            var message = match.Groups["message"].Value;
            _summaryShowContinuation = (level == "ERR" || level == "FTL");

            if (message.StartsWith("Patching {Patching succeeded}", StringComparison.Ordinal)) return;
            if (!_summaryShowContinuation && level != "WRN" && !IsMilestone(message)) return;

            _summaryBuilder.Append(match.Groups["time"].Value).Append("  ");
            if (_summaryShowContinuation) _summaryBuilder.Append("[错误] ");
            else if (level == "WRN") _summaryBuilder.Append("[警告] ");
            _summaryBuilder.AppendLine(message);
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
            string[] prefixes =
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
                "用户已取消"
            };
            for (int i = 0; i < prefixes.Length; i++)
            {
                if (message.StartsWith(prefixes[i], StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }
}
