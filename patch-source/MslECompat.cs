using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace MslWorkbench
{
    public static class MslECompat
    {
        private static int _hookRegistered;

        [ThreadStatic]
        private static HashSet<string> _resolving;

        private static readonly HashSet<string> AllowedExactNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "netstandard",
            "mscorlib",
            "WindowsBase",
            "PresentationCore",
            "PresentationFramework",
            "ReachFramework",
            "UIAutomationTypes",
            "UIAutomationProvider",
            "UIAutomationClient",
            "Newtonsoft.Json",
            "Serilog",
            "ModShardPackerReference",
            "ICSharpCode.SharpZipLib",
            "ModShardLauncher",
            "UndertaleModLib",
            "MslWorkbench"
        };

        static MslECompat()
        {
            EnsureAssemblyRedirect();
        }

        public static void EnsureAssemblyRedirect()
        {
            if (Interlocked.Exchange(ref _hookRegistered, 1) != 0)
                return;

            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }

        private static bool IsAllowedRedirect(string simpleName)
        {
            if (string.IsNullOrEmpty(simpleName))
                return false;

            // Never intercept satellite resource probes (e.g. *.resources).
            if (simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                return false;

            if (simpleName.StartsWith("System.", StringComparison.Ordinal) ||
                simpleName.StartsWith("Microsoft.", StringComparison.Ordinal) ||
                simpleName.StartsWith("Magick.NET", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return AllowedExactNames.Contains(simpleName);
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            if (string.IsNullOrEmpty(args?.Name))
                return null;

            AssemblyName req;
            try
            {
                req = new AssemblyName(args.Name);
            }
            catch
            {
                return null;
            }

            string simpleName = req.Name;
            if (!IsAllowedRedirect(simpleName))
                return null;

            HashSet<string> resolving = _resolving;
            if (resolving == null)
            {
                resolving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _resolving = resolving;
            }

            if (!resolving.Add(simpleName))
                return null;

            try
            {
                foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string loadedName = loaded.GetName().Name;
                    if (string.Equals(loadedName, simpleName, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }

                try
                {
                    return Assembly.Load(new AssemblyName(simpleName));
                }
                catch
                {
                    return null;
                }
            }
            finally
            {
                resolving.Remove(simpleName);
            }
        }

        private sealed class RawChunk
        {
            public string Name;
            public int Offset;
            public int Length;
        }

        /// <summary>
        /// Legacy compatibility fallback if anything invokes TryReadExtraSections directly.
        /// Primary 4/6-section reading is now handled directly by MslCompatEngine.ReadModFile.
        /// </summary>
        public static void TryReadExtraSections(FileStream fs, object modFile)
        {
            EnsureAssemblyRedirect();
            if (fs == null || modFile == null) return;

            Type modFileType = modFile.GetType();
            FieldInfo filesField = modFileType.GetField("Files", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (filesField == null) return;
            IList filesList = filesField.GetValue(modFile) as IList;
            if (filesList == null) return;

            Assembly mslAsm = modFileType.Assembly;
            Type chunkType = mslAsm.GetType("ModShardLauncher.FileChunk");
            if (chunkType == null) return;
            FieldInfo nameField = chunkType.GetField("name", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo offsetField = chunkType.GetField("offset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo lengthField = chunkType.GetField("length", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (nameField == null || offsetField == null || lengthField == null) return;

            long posAfter4 = fs.Position;
            long currentDataEnd = GetMaxEnd(filesList, offsetField, lengthField);

            // Standard 4-section SML already aligns to [4B dllLen]["MZ"...].
            if (MatchesTail(fs, posAfter4, currentDataEnd, requireMZ: true) ||
                MatchesTail(fs, posAfter4, currentDataEnd, requireMZ: false))
            {
                fs.Position = posAfter4;
                return;
            }

            // Try reading 2 extra sections (MSL-E 6-section header).
            fs.Position = posAfter4;
            var extra = new List<RawChunk>();
            long maxEnd = currentDataEnd;
            for (int sec = 0; sec < 2; sec++)
            {
                int count;
                if (!TryReadInt32(fs, out count) || count < 0 || count > 100000)
                {
                    fs.Position = posAfter4;
                    return;
                }
                for (int i = 0; i < count; i++)
                {
                    int nameLen;
                    if (!TryReadInt32(fs, out nameLen) || nameLen < 0 || nameLen > 4096 || fs.Position + nameLen + 8 > fs.Length)
                    {
                        fs.Position = posAfter4;
                        return;
                    }
                    byte[] nameBytes = new byte[nameLen];
                    if (ReadExact(fs, nameBytes, nameLen) != nameLen)
                    {
                        fs.Position = posAfter4;
                        return;
                    }
                    int off;
                    int len;
                    if (!TryReadInt32(fs, out off) || !TryReadInt32(fs, out len) || off < 0 || len < 0)
                    {
                        fs.Position = posAfter4;
                        return;
                    }
                    long end = (long)off + len;
                    if (end > maxEnd) maxEnd = end;
                    extra.Add(new RawChunk
                    {
                        Name = Encoding.UTF8.GetString(nameBytes),
                        Offset = off,
                        Length = len
                    });
                }
            }

            long posAfter6 = fs.Position;
            if (!MatchesTail(fs, posAfter6, maxEnd, requireMZ: true) &&
                !MatchesTail(fs, posAfter6, maxEnd, requireMZ: false))
            {
                fs.Position = posAfter4;
                return;
            }

            foreach (RawChunk c in extra)
            {
                object chunk = Activator.CreateInstance(chunkType);
                nameField.SetValue(chunk, c.Name);
                offsetField.SetValue(chunk, c.Offset);
                lengthField.SetValue(chunk, c.Length);
                filesList.Add(chunk);
            }
            fs.Position = posAfter6;
        }

        private static long GetMaxEnd(IList filesList, FieldInfo offsetField, FieldInfo lengthField)
        {
            long maxEnd = 0;
            for (int i = 0; i < filesList.Count; i++)
            {
                object item = filesList[i];
                int off = (int)offsetField.GetValue(item);
                int len = (int)lengthField.GetValue(item);
                long end = (long)off + len;
                if (end > maxEnd) maxEnd = end;
            }
            return maxEnd;
        }

        private static bool MatchesTail(FileStream fs, long dataStart, long dataLen, bool requireMZ)
        {
            long tailPos = dataStart + dataLen;
            if (tailPos < dataStart || tailPos + 4 > fs.Length) return false;
            fs.Position = tailPos;
            int dllLen;
            if (!TryReadInt32(fs, out dllLen) || dllLen <= 0) return false;
            if (tailPos + 4L + dllLen != fs.Length) return false;
            if (requireMZ)
            {
                if (dllLen < 64) return false;
                byte[] mz = new byte[2];
                if (ReadExact(fs, mz, 2) != 2) return false;
                return mz[0] == 0x4D && mz[1] == 0x5A;
            }
            return true;
        }

        private static bool TryReadInt32(FileStream fs, out int value)
        {
            byte[] buf = new byte[4];
            if (ReadExact(fs, buf, 4) != 4)
            {
                value = 0;
                return false;
            }
            value = BitConverter.ToInt32(buf, 0);
            return true;
        }

        private static int ReadExact(FileStream fs, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = fs.Read(buffer, total, count - total);
                if (read <= 0) break;
                total += read;
            }
            return total;
        }
    }
}
