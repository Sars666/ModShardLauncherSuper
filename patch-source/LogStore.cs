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

        public LogSnapshot TryRefresh(out bool changed, out string statusText)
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

                string raw;
                long actualLength;
                bool truncated = false;
                using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    actualLength = stream.Length;
                    statusText = Loc.Fmt("log_disk_hint", file.Name, actualLength / 1024.0);
                    if (_cached != null && string.Equals(file.FullName, _lastPath, StringComparison.OrdinalIgnoreCase) && actualLength == _lastLength)
                    {
                        return _cached;
                    }

                    if (actualLength > LiveViewLimitBytes)
                    {
                        stream.Seek(-LiveViewLimitBytes, SeekOrigin.End);
                        truncated = true;
                    }
                    long offset = stream.Position;
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    {
                        if (offset != 0) reader.ReadLine();
                        raw = reader.ReadToEnd();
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
                    RawText = truncated
                        ? "[提示：界面仅预览最近 2 MB，完整原始日志已原样保留在磁盘：" + file.FullName + "]\r\n" + raw
                        : raw,
                    SummaryText = Summarize(raw)
                };
                changed = true;
                return _cached;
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
