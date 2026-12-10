using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ModShardLauncher;
using Serilog;
using UndertaleModLib;
using UndertaleModLib.Models;
using UndertaleModLib.Util;

namespace MslWorkbench
{
    public static class MslFastTextureLoader
    {
        private const int MaxAtlasSize = 2048;
        private const int AtlasPadding = 2;
        private const uint CacheMagic = 0x5845544D; // "MTEX"
        private const int CacheFormatVersion = 2;

        private static readonly Regex SprFrameRegex = new Regex(@"^(.+?)(?:_(-*\d+))*$", RegexOptions.Compiled);

        private static readonly string[] SpriteDirSegments =
        {
            "sprites",
            "textures",
            "sprite",
            "spr"
        };

        private sealed class DecodedTexture
        {
            public string ChunkName;
            public string SourceFileName;
            public string SpriteName;
            public int Frame;
            public int Width;
            public int Height;
            public byte[] Bgra;
            public byte[] Mask;
        }

        private sealed class CachedAtlasPage
        {
            public int Width;
            public int Height;
            public byte[] PngBytes;
        }

        private sealed class CachedSpritePlacement
        {
            public int PageIndex;
            public ushort X;
            public ushort Y;
            public ushort Width;
            public ushort Height;
            public string SpriteName;
            public int Frame;
            public byte[] Mask;
        }

        private sealed class CachedModAtlasSet
        {
            public List<CachedAtlasPage> Pages = new List<CachedAtlasPage>();
            public List<CachedSpritePlacement> Placements = new List<CachedSpritePlacement>();
        }

        private struct IntRect
        {
            public int X;
            public int Y;
            public int W;
            public int H;

            public IntRect(int x, int y, int w, int h)
            {
                X = x;
                Y = y;
                W = w;
                H = h;
            }
        }

        private static readonly ConcurrentDictionary<string, Lazy<CachedModAtlasSet>> MemoryCache =
            new ConcurrentDictionary<string, Lazy<CachedModAtlasSet>>(StringComparer.OrdinalIgnoreCase);

        private static string GetCacheDirectory()
        {
            return Path.Combine(AppContext.BaseDirectory, "cache", "textures");
        }

        /// <summary>
        /// Clears the in-memory texture atlas cache (and optionally deletes on-disk .mtex caches).
        /// </summary>
        public static void ResetCaches()
        {
            ResetCaches(clearDisk: false);
        }

        public static void ResetCaches(bool clearDisk)
        {
            MemoryCache.Clear();
            if (!clearDisk) return;

            try
            {
                string dir = GetCacheDirectory();
                if (Directory.Exists(dir))
                {
                    foreach (string file in Directory.EnumerateFiles(dir, "*.mtex"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to clear disk texture cache.");
            }
        }

        /// <summary>
        /// Pre-decodes, packs, and caches atlases for multiple mods in parallel on background threads.
        /// Strictly read-only with respect to UndertaleData.
        /// </summary>
        public static Task PreloadTexturesAsync(IReadOnlyList<ModFile> mods)
        {
            if (mods == null || mods.Count == 0)
                return Task.CompletedTask;

            var snapshot = new List<ModFile>(mods.Count);
            for (int i = 0; i < mods.Count; i++)
            {
                if (mods[i] != null)
                    snapshot.Add(mods[i]);
            }

            if (snapshot.Count == 0)
                return Task.CompletedTask;

            return Task.Run(() =>
            {
                Parallel.ForEach(snapshot, mod =>
                {
                    try
                    {
                        GetOrBuildAtlasSet(mod);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "PreloadTexturesAsync failed for mod '{0}'; will retry synchronously.", mod?.Name ?? "<null>");
                    }
                });
            });
        }

        /// <summary>
        /// Trampoline target for ModShardLauncher.TextureLoader::LoadTextures(ModFile).
        /// Commits cached/packed atlases, TexturePageItems, and Sprites deterministically to ModLoader.Data,
        /// then applies any MSL-E Audio/Font/Shader resources.
        /// </summary>
        public static void LoadTextures(ModFile modFile)
        {
            if (modFile == null) return;

            UndertaleData data = DataLoader.data;
            if (data == null)
                throw new InvalidOperationException("DataLoader.data is null when calling LoadTextures.");

            CachedModAtlasSet atlasSet = GetOrBuildAtlasSet(modFile);
            if (atlasSet != null && atlasSet.Pages.Count > 0)
            {
                CommitAtlasSetToData(data, modFile.Name, atlasSet);
            }

            // Automatically load MSL-E s3/s4/s5 resources (O(1) no-op if none exist).
            MslCompatEngine.LoadModExtraResources(modFile);
        }

        private static CachedModAtlasSet GetOrBuildAtlasSet(ModFile modFile)
        {
            string fingerprint = MslCompatEngine.GetModFingerprint(modFile);
            string cacheKey = $"{modFile.Name}|{fingerprint}|v{CacheFormatVersion}";

            Lazy<CachedModAtlasSet> lazy = MemoryCache.GetOrAdd(
                cacheKey,
                _ => new Lazy<CachedModAtlasSet>(() => LoadFromDiskOrBuild(modFile, fingerprint)));

            try
            {
                return lazy.Value;
            }
            catch
            {
                MemoryCache.TryRemove(cacheKey, out _);
                throw;
            }
        }

        private static CachedModAtlasSet LoadFromDiskOrBuild(ModFile modFile, string fingerprint)
        {
            string diskPath = GetDiskCachePath(fingerprint);
            if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
            {
                CachedModAtlasSet cached = TryReadDiskCache(diskPath);
                if (cached != null)
                {
                    if (cached.Placements.Count > 0)
                    {
                        Log.Information("Loaded {0} sprites ({1} atlas pages) for '{2}' from disk texture cache.",
                            cached.Placements.Count, cached.Pages.Count, modFile.Name);
                    }
                    return cached;
                }
            }

            CachedModAtlasSet built = BuildAtlasSet(modFile);
            if (!string.IsNullOrEmpty(diskPath))
            {
                TryWriteDiskCache(diskPath, built);
            }
            return built;
        }

        private static CachedModAtlasSet BuildAtlasSet(ModFile modFile)
        {
            var result = new CachedModAtlasSet();
            List<FileChunk> chunks = SelectTextureChunks(modFile);
            if (chunks.Count == 0)
                return result;

            // 1. Decode all PNGs in parallel (single pass -> BGRA + exact collision mask).
            DecodedTexture[] decoded = new DecodedTexture[chunks.Count];
            Parallel.For(0, chunks.Count, i =>
            {
                FileChunk chunk = chunks[i];
                try
                {
                    byte[] pngBytes = MslCompatEngine.GetFile(modFile, chunk.name);
                    if (pngBytes == null || pngBytes.Length == 0)
                        return;

                    if (!TryDecodePngToBgra(pngBytes, out int w, out int h, out byte[] bgra))
                    {
                        Log.Error("Cannot decode PNG texture '{0}' in mod '{1}'.", chunk.name, modFile.Name);
                        return;
                    }

                    if (w <= 0 || h <= 0 || w > MaxAtlasSize || h > MaxAtlasSize)
                    {
                        Log.Error("Texture '{0}' ({1}x{2}) exceeds max atlas size {3} in mod '{4}'; skipping.",
                            chunk.name, w, h, MaxAtlasSize, modFile.Name);
                        return;
                    }

                    string sourceFileName = Path.GetFileName(chunk.name.Replace('/', '\\'));
                    ParseSpriteNameAndFrame(sourceFileName, out string spriteName, out int frame);

                    byte[] mask = ComputeCollisionMask(bgra, w, h);

                    decoded[i] = new DecodedTexture
                    {
                        ChunkName = chunk.name,
                        SourceFileName = sourceFileName,
                        SpriteName = spriteName,
                        Frame = frame,
                        Width = w,
                        Height = h,
                        Bgra = bgra,
                        Mask = mask
                    };
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to decode texture '{0}' in mod '{1}'.", chunk.name, modFile.Name);
                }
            });

            var validTextures = new List<DecodedTexture>(chunks.Count);
            for (int i = 0; i < decoded.Length; i++)
            {
                if (decoded[i] != null)
                    validTextures.Add(decoded[i]);
            }

            if (validTextures.Count == 0)
                return result;

            // 2. Pack into minimal power-of-2 atlas pages using MaxRects BSSF.
            List<(int AtlasW, int AtlasH, List<(DecodedTexture Tex, IntRect Rect)> Items)> pages = PackIntoAtlases(validTextures);

            // 3. Composite BGRA buffers & encode each atlas page to PNG in parallel.
            CachedAtlasPage[] encodedPages = new CachedAtlasPage[pages.Count];
            Parallel.For(0, pages.Count, pIdx =>
            {
                var page = pages[pIdx];
                byte[] atlasBgra = new byte[page.AtlasW * page.AtlasH * 4];
                int atlasStride = page.AtlasW * 4;

                for (int k = 0; k < page.Items.Count; k++)
                {
                    var item = page.Items[k];
                    int srcStride = item.Tex.Width * 4;
                    int dstXOffset = item.Rect.X * 4;
                    for (int row = 0; row < item.Tex.Height; row++)
                    {
                        Buffer.BlockCopy(
                            item.Tex.Bgra,
                            row * srcStride,
                            atlasBgra,
                            (item.Rect.Y + row) * atlasStride + dstXOffset,
                            srcStride);
                    }
                }

                byte[] pngBytes = EncodeBgraToPng(atlasBgra, page.AtlasW, page.AtlasH);
                encodedPages[pIdx] = new CachedAtlasPage
                {
                    Width = page.AtlasW,
                    Height = page.AtlasH,
                    PngBytes = pngBytes
                };
            });

            result.Pages.AddRange(encodedPages);

            for (int pIdx = 0; pIdx < pages.Count; pIdx++)
            {
                var items = pages[pIdx].Items;
                for (int k = 0; k < items.Count; k++)
                {
                    var item = items[k];
                    result.Placements.Add(new CachedSpritePlacement
                    {
                        PageIndex = pIdx,
                        X = (ushort)item.Rect.X,
                        Y = (ushort)item.Rect.Y,
                        Width = (ushort)item.Tex.Width,
                        Height = (ushort)item.Tex.Height,
                        SpriteName = item.Tex.SpriteName,
                        Frame = item.Tex.Frame,
                        Mask = item.Tex.Mask
                    });
                }
            }

            // Sort placements deterministically by (SpriteName, Frame) so frame 0 is always created first
            // and multi-frame sprites never leave null TextureEntry placeholders.
            result.Placements.Sort((a, b) =>
            {
                int cmp = StringComparer.Ordinal.Compare(a.SpriteName, b.SpriteName);
                return cmp != 0 ? cmp : a.Frame.CompareTo(b.Frame);
            });

            Log.Information("Packed {0} textures into {1} atlas page(s) for mod '{2}'.",
                result.Placements.Count, result.Pages.Count, modFile.Name);

            return result;
        }

        private static void CommitAtlasSetToData(UndertaleData data, string modName, CachedModAtlasSet atlasSet)
        {
            var embeddedPages = new UndertaleEmbeddedTexture[atlasSet.Pages.Count];
            for (int p = 0; p < atlasSet.Pages.Count; p++)
            {
                CachedAtlasPage page = atlasSet.Pages[p];
                var tex = new UndertaleEmbeddedTexture
                {
                    Name = data.Strings.MakeString(modName)
                };
                tex.TextureData.Image = GMImage.FromPng(page.PngBytes, false);
                data.EmbeddedTextures.Add(tex);
                embeddedPages[p] = tex;
            }

            for (int i = 0; i < atlasSet.Placements.Count; i++)
            {
                CachedSpritePlacement pl = atlasSet.Placements[i];
                UndertaleEmbeddedTexture pageTex = embeddedPages[pl.PageIndex];

                UndertaleTexturePageItem pageItem = Msl.CreateTexureItem(
                    pageTex,
                    new RectTexture(pl.X, pl.Y, pl.Width, pl.Height),
                    new RectTexture(0, 0, pl.Width, pl.Height),
                    new BoundingData<ushort>(pl.Width, pl.Height));

                data.TexturePageItems.Add(pageItem);

                var texEntry = new UndertaleSprite.TextureEntry { Texture = pageItem };
                UndertaleSprite existing = data.Sprites.ByName(pl.SpriteName);

                if (existing == null)
                {
                    UndertaleSprite sprite = Msl.CreateSpriteNoCollisionMasks(
                        pl.SpriteName,
                        new MarginData(0, pl.Height - 1, 0, pl.Width - 1),
                        new OriginData(0, 0),
                        new BoundingData<uint>(pl.Width, pl.Height));

                    for (int f = 0; f < pl.Frame; f++)
                    {
                        sprite.Textures.Add(null);
                    }

                    UndertaleSprite.MaskEntry maskEntry = sprite.NewMaskEntry();
                    if (pl.Mask != null && maskEntry.Data != null)
                    {
                        int copyLen = Math.Min(maskEntry.Data.Length, pl.Mask.Length);
                        Buffer.BlockCopy(pl.Mask, 0, maskEntry.Data, 0, copyLen);
                    }
                    sprite.CollisionMasks.Add(maskEntry);

                    sprite.Textures.Add(texEntry);
                    data.Sprites.Add(sprite);
                }
                else
                {
                    if (pl.Frame > existing.Textures.Count - 1)
                    {
                        while (pl.Frame > existing.Textures.Count - 1)
                        {
                            existing.Textures.Add(texEntry);
                        }
                    }
                    else
                    {
                        existing.Textures[pl.Frame] = texEntry;
                    }
                }
            }
        }

        // =========================================================================
        // SPRITE FILTERING (ELIMINATES HORSERIDING 37 JUNK PNGS & ICON.PNG LEAKS)
        // =========================================================================

        private static List<FileChunk> SelectTextureChunks(ModFile modFile)
        {
            var allPngs = new List<FileChunk>();
            var spriteDirPngs = new List<FileChunk>();

            if (modFile?.Files == null)
                return allPngs;

            for (int i = 0; i < modFile.Files.Count; i++)
            {
                FileChunk chunk = modFile.Files[i];
                if (chunk == null || string.IsNullOrEmpty(chunk.name))
                    continue;

                if (!chunk.name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (IsTopLevelIcon(chunk.name))
                    continue;

                allPngs.Add(chunk);
                if (IsInsideSpriteDirectory(chunk.name))
                {
                    spriteDirPngs.Add(chunk);
                }
            }

            // Conditional directory whitelist:
            // If the mod organizes sprites under Sprites/Textures/sprite/spr, load ONLY from those directories
            // (eliminating art-source folders like HorseRiding\visuels_sources\originaux\*).
            // Legacy mods without those directories retain full backwards compatibility.
            List<FileChunk> selected = spriteDirPngs.Count > 0 ? spriteDirPngs : allPngs;

            // Deduplicate identical sprite filenames within the same mod (first wins cleanly).
            var deduped = new List<FileChunk>(selected.Count);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selected.Count; i++)
            {
                string fileName = Path.GetFileName(selected[i].name.Replace('/', '\\'));
                if (seenNames.Add(fileName))
                {
                    deduped.Add(selected[i]);
                }
            }

            return deduped;
        }

        private static bool IsTopLevelIcon(string chunkName)
        {
            string norm = chunkName.Replace('/', '\\').TrimStart('\\');
            string fileName = Path.GetFileName(norm);
            if (!string.Equals(fileName, "icon.png", StringComparison.OrdinalIgnoreCase))
                return false;

            int firstSlash = norm.IndexOf('\\');
            int lastSlash = norm.LastIndexOf('\\');
            // "icon.png" or "<AnyModFolder>\icon.png"
            return firstSlash < 0 || firstSlash == lastSlash;
        }

        private static bool IsInsideSpriteDirectory(string chunkName)
        {
            string[] parts = chunkName.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            // Exclude the filename itself (parts.Length - 1).
            for (int i = 0; i < parts.Length - 1; i++)
            {
                string seg = parts[i];
                for (int s = 0; s < SpriteDirSegments.Length; s++)
                {
                    if (string.Equals(seg, SpriteDirSegments[s], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private static void ParseSpriteNameAndFrame(string sourceFileName, out string spriteName, out int frame)
        {
            string baseName = Path.GetFileNameWithoutExtension(sourceFileName);
            System.Text.RegularExpressions.Match m = SprFrameRegex.Match(baseName);
            if (m.Success)
            {
                spriteName = m.Groups[1].Value;
                if (int.TryParse(m.Groups[2].Value, out int parsed) && parsed >= 0)
                {
                    frame = parsed;
                    return;
                }
            }
            spriteName = baseName;
            frame = 0;
        }

        // =========================================================================
        // SINGLE-PASS WIC PNG DECODE/ENCODE + BIT-EXACT COLLISION MASK
        // =========================================================================

        private static bool TryDecodePngToBgra(byte[] pngBytes, out int width, out int height, out byte[] bgra)
        {
            // Fast path: native WPF WIC (truly multi-threaded, zero GDI+ global lock, zero GDI handle leaks).
            try
            {
                using (var ms = new MemoryStream(pngBytes, writable: false))
                {
                    var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapSource source = decoder.Frames[0];
                    if (source.Format != PixelFormats.Bgra32)
                    {
                        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                        converted.Freeze();
                        source = converted;
                    }

                    width = source.PixelWidth;
                    height = source.PixelHeight;
                    int stride = width * 4;
                    bgra = new byte[stride * height];
                    source.CopyPixels(bgra, stride, 0);
                    return true;
                }
            }
            catch
            {
                // Fallback to System.Drawing LockBits if WIC rejects an unusual PNG encoding.
            }

            try
            {
                using (var ms = new MemoryStream(pngBytes, writable: false))
                using (var raw = new Bitmap(ms))
                using (var bmp = raw.PixelFormat == System.Drawing.Imaging.PixelFormat.Format32bppArgb
                    ? new Bitmap(raw)
                    : ConvertBitmapTo32bppArgb(raw))
                {
                    width = bmp.Width;
                    height = bmp.Height;
                    int stride = width * 4;
                    bgra = new byte[stride * height];

                    BitmapData bd = bmp.LockBits(
                        new Rectangle(0, 0, width, height),
                        ImageLockMode.ReadOnly,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        if (bd.Stride == stride)
                        {
                            Marshal.Copy(bd.Scan0, bgra, 0, bgra.Length);
                        }
                        else
                        {
                            for (int y = 0; y < height; y++)
                            {
                                Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), bgra, y * stride, stride);
                            }
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }
                    return true;
                }
            }
            catch
            {
                width = 0;
                height = 0;
                bgra = null;
                return false;
            }
        }

        private static Bitmap ConvertBitmapTo32bppArgb(Bitmap source)
        {
            var copy = new Bitmap(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(copy))
            {
                g.DrawImage(source, 0, 0, source.Width, source.Height);
            }
            return copy;
        }

        private static byte[] EncodeBgraToPng(byte[] bgra, int width, int height)
        {
            BitmapSource bmp = BitmapSource.Create(
                width,
                height,
                96.0,
                96.0,
                PixelFormats.Bgra32,
                null,
                bgra,
                width * 4);
            bmp.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var ms = new MemoryStream(width * height))
            {
                encoder.Save(ms);
                return ms.ToArray();
            }
        }

        /// <summary>
        /// Computes GameMaker collision mask bit-for-bit identically to vanilla TextureLoader
        /// (row-aligned to 8 pixels, MSB-first bit packing where alpha > 0 sets bit 7-(x&7)).
        /// </summary>
        private static byte[] ComputeCollisionMask(byte[] bgra, int width, int height)
        {
            int rowBytes = (width + 7) >> 3;
            byte[] mask = new byte[rowBytes * height];
            int srcStride = width * 4;

            for (int y = 0; y < height; y++)
            {
                int srcRow = y * srcStride;
                int dstRow = y * rowBytes;
                for (int x = 0; x < width; x++)
                {
                    if (bgra[srcRow + (x << 2) + 3] > 0)
                    {
                        mask[dstRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                    }
                }
            }

            return mask;
        }

        // =========================================================================
        // MAXRECTS (BEST SHORT SIDE FIT) POWER-OF-2 BIN PACKER
        // =========================================================================

        private static List<(int AtlasW, int AtlasH, List<(DecodedTexture Tex, IntRect Rect)> Items)> PackIntoAtlases(
            List<DecodedTexture> textures)
        {
            // Sort descending by max(w, h) then area for high packing density and determinism.
            var remaining = new List<DecodedTexture>(textures);
            remaining.Sort((a, b) =>
            {
                int maxA = Math.Max(a.Width, a.Height);
                int maxB = Math.Max(b.Width, b.Height);
                int cmp = maxB.CompareTo(maxA);
                if (cmp != 0) return cmp;
                cmp = (b.Width * b.Height).CompareTo(a.Width * a.Height);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.SourceFileName, b.SourceFileName);
            });

            var result = new List<(int AtlasW, int AtlasH, List<(DecodedTexture Tex, IntRect Rect)> Items)>();

            while (remaining.Count > 0)
            {
                // Estimate smallest candidate power-of-2 bin size that could hold all remaining textures.
                long totalArea = 0;
                int maxDim = 16;
                for (int i = 0; i < remaining.Count; i++)
                {
                    int w = remaining[i].Width;
                    int h = remaining[i].Height;
                    totalArea += (long)(w + AtlasPadding) * (h + AtlasPadding);
                    if (w > maxDim) maxDim = w;
                    if (h > maxDim) maxDim = h;
                }

                int startSize = NextPow2(Math.Max(maxDim, (int)Math.Ceiling(Math.Sqrt(totalArea))));
                if (startSize > MaxAtlasSize) startSize = MaxAtlasSize;

                List<(DecodedTexture Tex, IntRect Rect)> placed = null;
                List<DecodedTexture> leftover = null;

                for (int binSize = startSize; binSize <= MaxAtlasSize; binSize <<= 1)
                {
                    PackSingleBin(remaining, binSize, binSize, out placed, out leftover);
                    if (leftover.Count == 0 || binSize == MaxAtlasSize)
                        break;
                }

                // Safety guard against stall if anything unexpectedly didn't place.
                if (placed == null || placed.Count == 0)
                {
                    DecodedTexture single = remaining[0];
                    remaining.RemoveAt(0);
                    int pw = NextPow2(single.Width);
                    int ph = NextPow2(single.Height);
                    result.Add((pw, ph, new List<(DecodedTexture, IntRect)> { (single, new IntRect(0, 0, single.Width, single.Height)) }));
                    continue;
                }

                int usedW = 16;
                int usedH = 16;
                for (int i = 0; i < placed.Count; i++)
                {
                    IntRect r = placed[i].Rect;
                    if (r.X + r.W > usedW) usedW = r.X + r.W;
                    if (r.Y + r.H > usedH) usedH = r.Y + r.H;
                }

                int finalW = Math.Min(MaxAtlasSize, NextPow2(usedW));
                int finalH = Math.Min(MaxAtlasSize, NextPow2(usedH));
                result.Add((finalW, finalH, placed));
                remaining = leftover;
            }

            return result;
        }

        private static void PackSingleBin(
            List<DecodedTexture> input,
            int binW,
            int binH,
            out List<(DecodedTexture Tex, IntRect Rect)> placed,
            out List<DecodedTexture> leftover)
        {
            placed = new List<(DecodedTexture, IntRect)>(input.Count);
            leftover = new List<DecodedTexture>();

            var freeRects = new List<IntRect>(64)
            {
                new IntRect(0, 0, binW, binH)
            };

            for (int i = 0; i < input.Count; i++)
            {
                DecodedTexture tex = input[i];
                int bestShortSide = int.MaxValue;
                int bestLongSide = int.MaxValue;
                int bestIdx = -1;

                for (int f = 0; f < freeRects.Count; f++)
                {
                    IntRect fr = freeRects[f];
                    if (tex.Width <= fr.W && tex.Height <= fr.H)
                    {
                        int leftX = fr.W - tex.Width;
                        int leftY = fr.H - tex.Height;
                        int shortSide = Math.Min(leftX, leftY);
                        int longSide = Math.Max(leftX, leftY);
                        if (shortSide < bestShortSide || (shortSide == bestShortSide && longSide < bestLongSide))
                        {
                            bestShortSide = shortSide;
                            bestLongSide = longSide;
                            bestIdx = f;
                        }
                    }
                }

                if (bestIdx < 0)
                {
                    leftover.Add(tex);
                    continue;
                }

                IntRect target = freeRects[bestIdx];
                var usedRect = new IntRect(target.X, target.Y, tex.Width, tex.Height);
                placed.Add((tex, usedRect));

                // Carve padded exclusion box so adjacent textures always maintain >= AtlasPadding gap.
                int padW = Math.Min(binW - usedRect.X, usedRect.W + AtlasPadding);
                int padH = Math.Min(binH - usedRect.Y, usedRect.H + AtlasPadding);
                var paddedUsed = new IntRect(usedRect.X, usedRect.Y, padW, padH);

                SplitFreeRects(freeRects, paddedUsed);
                PruneFreeRects(freeRects);
            }
        }

        private static void SplitFreeRects(List<IntRect> freeRects, IntRect used)
        {
            int count = freeRects.Count;
            for (int i = 0; i < count; i++)
            {
                IntRect fr = freeRects[i];
                if (used.X >= fr.X + fr.W || used.X + used.W <= fr.X ||
                    used.Y >= fr.Y + fr.H || used.Y + used.H <= fr.Y)
                {
                    continue;
                }

                // Remove overlapping free rect and replace with up to 4 non-overlapping splits.
                freeRects.RemoveAt(i);
                i--;
                count--;

                if (used.Y > fr.Y && used.Y < fr.Y + fr.H)
                    freeRects.Add(new IntRect(fr.X, fr.Y, fr.W, used.Y - fr.Y));

                if (used.Y + used.H < fr.Y + fr.H)
                    freeRects.Add(new IntRect(fr.X, used.Y + used.H, fr.W, (fr.Y + fr.H) - (used.Y + used.H)));

                if (used.X > fr.X && used.X < fr.X + fr.W)
                    freeRects.Add(new IntRect(fr.X, fr.Y, used.X - fr.X, fr.H));

                if (used.X + used.W < fr.X + fr.W)
                    freeRects.Add(new IntRect(used.X + used.W, fr.Y, (fr.X + fr.W) - (used.X + used.W), fr.H));
            }
        }

        private static void PruneFreeRects(List<IntRect> freeRects)
        {
            for (int i = 0; i < freeRects.Count; i++)
            {
                IntRect a = freeRects[i];
                for (int j = i + 1; j < freeRects.Count; j++)
                {
                    IntRect b = freeRects[j];
                    if (Contains(b, a))
                    {
                        freeRects.RemoveAt(i);
                        i--;
                        break;
                    }
                    if (Contains(a, b))
                    {
                        freeRects.RemoveAt(j);
                        j--;
                    }
                }
            }
        }

        private static bool Contains(IntRect outer, IntRect inner)
        {
            return inner.X >= outer.X &&
                   inner.Y >= outer.Y &&
                   inner.X + inner.W <= outer.X + outer.W &&
                   inner.Y + inner.H <= outer.Y + outer.H;
        }

        private static int NextPow2(int value)
        {
            if (value <= 16) return 16;
            int p = 16;
            while (p < value && p < MaxAtlasSize)
                p <<= 1;
            return p;
        }

        // =========================================================================
        // PER-MOD DISK ATLAS CACHE (<AppDir>\cache\textures\<fingerprint>.mtex)
        // =========================================================================

        private static string GetDiskCachePath(string fingerprint)
        {
            if (string.IsNullOrEmpty(fingerprint)) return null;
            string safe = fingerprint.Length > 32 ? fingerprint.Substring(0, 32) : fingerprint;
            return Path.Combine(GetCacheDirectory(), $"{safe}_v{CacheFormatVersion}.mtex");
        }

        private static CachedModAtlasSet TryReadDiskCache(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false))
                {
                    if (br.ReadUInt32() != CacheMagic) return null;
                    if (br.ReadInt32() != CacheFormatVersion) return null;

                    int pageCount = br.ReadInt32();
                    if (pageCount < 0 || pageCount > 256) return null;

                    var set = new CachedModAtlasSet();
                    for (int p = 0; p < pageCount; p++)
                    {
                        int w = br.ReadInt32();
                        int h = br.ReadInt32();
                        int pngLen = br.ReadInt32();
                        if (w <= 0 || h <= 0 || pngLen <= 0 || pngLen > 64 * 1024 * 1024) return null;
                        byte[] png = br.ReadBytes(pngLen);
                        if (png.Length != pngLen) return null;

                        set.Pages.Add(new CachedAtlasPage
                        {
                            Width = w,
                            Height = h,
                            PngBytes = png
                        });
                    }

                    int placementCount = br.ReadInt32();
                    if (placementCount < 0 || placementCount > 100000) return null;

                    for (int i = 0; i < placementCount; i++)
                    {
                        int pageIndex = br.ReadInt32();
                        ushort x = br.ReadUInt16();
                        ushort y = br.ReadUInt16();
                        ushort w = br.ReadUInt16();
                        ushort h = br.ReadUInt16();
                        string spriteName = br.ReadString();
                        int frame = br.ReadInt32();
                        int maskLen = br.ReadInt32();
                        if (pageIndex < 0 || pageIndex >= pageCount || maskLen < 0 || maskLen > 16 * 1024 * 1024)
                            return null;
                        byte[] mask = maskLen > 0 ? br.ReadBytes(maskLen) : Array.Empty<byte>();
                        if (mask.Length != maskLen) return null;

                        set.Placements.Add(new CachedSpritePlacement
                        {
                            PageIndex = pageIndex,
                            X = x,
                            Y = y,
                            Width = w,
                            Height = h,
                            SpriteName = spriteName,
                            Frame = frame,
                            Mask = mask
                        });
                    }

                    return set;
                }
            }
            catch
            {
                return null;
            }
        }

        private static void TryWriteDiskCache(string path, CachedModAtlasSet set)
        {
            if (set == null) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
                    {
                        bw.Write(CacheMagic);
                        bw.Write(CacheFormatVersion);

                        bw.Write(set.Pages.Count);
                        for (int p = 0; p < set.Pages.Count; p++)
                        {
                            CachedAtlasPage page = set.Pages[p];
                            bw.Write(page.Width);
                            bw.Write(page.Height);
                            bw.Write(page.PngBytes.Length);
                            bw.Write(page.PngBytes);
                        }

                        bw.Write(set.Placements.Count);
                        for (int i = 0; i < set.Placements.Count; i++)
                        {
                            CachedSpritePlacement pl = set.Placements[i];
                            bw.Write(pl.PageIndex);
                            bw.Write(pl.X);
                            bw.Write(pl.Y);
                            bw.Write(pl.Width);
                            bw.Write(pl.Height);
                            bw.Write(pl.SpriteName ?? string.Empty);
                            bw.Write(pl.Frame);
                            byte[] mask = pl.Mask ?? Array.Empty<byte>();
                            bw.Write(mask.Length);
                            if (mask.Length > 0) bw.Write(mask);
                        }
                    }

                    File.Move(tmp, path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmp))
                    {
                        try { File.Delete(tmp); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to write disk texture cache '{0}'.", path);
            }
        }
    }
}
