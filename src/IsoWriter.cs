using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace DualPaneFinder
{
    /// <summary>
    /// Pure C# (.NET Framework 4.x) uncompressed streaming ISO 9660 Level 3 + Joliet (UCS-2 Level 3) writer.
    /// Produces Windows-native mountable .iso images with Unicode filenames, deep directory trees,
    /// and 4GB+ multi-extent file support without external dependencies.
    /// </summary>
    public static class IsoWriter
    {
        private const int SectorSize = 2048;
        // Largest sector-aligned chunk that fits inside an unsigned 32-bit ISO 9660 extent size field.
        private const long MaxExtentBytes = 4294965248L; // 0xFFFFF800
        private const int MaxJolietNameChars = 103;
        private const int MaxPathTableDirectories = 65535;
        private const int StreamBufferSize = 1024 * 1024; // 1 MB sequential I/O buffer

        private sealed class IsoDirNode
        {
            public string FullPath;
            public string OriginalName;
            public IsoDirNode Parent;
            public DateTime LastWriteTime;

            public string PvdName;
            public byte[] PvdNameBytes;
            public string SvdName;
            public byte[] SvdNameBytes;

            public List<IsoDirNode> SubDirs = new List<IsoDirNode>();
            public List<IsoFileNode> Files = new List<IsoFileNode>();

            // Path table 1-based indices (assigned independently per descriptor tree in BFS order)
            public ushort PvdPathIndex;
            public ushort SvdPathIndex;

            public uint PvdLba;
            public uint PvdByteSize;
            public uint SvdLba;
            public uint SvdByteSize;
        }

        private sealed class IsoFileNode
        {
            public string FullPath;
            public string OriginalName;
            public string RelativeDisplayPath;
            public long Size;
            public DateTime LastWriteTime;

            public byte[] PvdNameBytes;
            public byte[] SvdNameBytes;

            public uint StartLba;
        }

        private sealed class DirRecordEntry
        {
            public bool IsDirectory;
            public byte[] IdentifierBytes;
            public uint Lba;
            public uint ByteLength;
            public DateTime Timestamp;
            public byte Flags;
        }

        public static void CreateFromDirectory(
            string sourceDir,
            string destIsoPath,
            string volumeLabel,
            string displayRootPrefix,
            CancellationToken token,
            Action<string, long, bool> onFileProgress)
        {
            if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
                throw new DirectoryNotFoundException("원본 폴더를 찾을 수 없습니다: " + sourceDir);

            string destDir = Path.GetDirectoryName(destIsoPath);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            // 1. Scan directory tree in memory
            List<IsoFileNode> allFiles = new List<IsoFileNode>();
            int dirCount = 0;
            IsoDirNode root = BuildDirectoryTree(
                sourceDir,
                null,
                string.IsNullOrEmpty(displayRootPrefix) ? Path.GetFileName(sourceDir.TrimEnd('\\')) : displayRootPrefix,
                token,
                allFiles,
                ref dirCount);

            if (dirCount > MaxPathTableDirectories)
            {
                throw new InvalidOperationException(
                    "ISO 9660 규격상 단일 ISO 이미지의 최대 폴더 수(" + MaxPathTableDirectories + "개)를 초과했습니다. 폴더째 복사 방식을 사용해 주세요.");
            }

            // 2. Build BFS path tables (separately sorted for PVD and SVD per ECMA-119)
            List<IsoDirNode> pvdDirs = BuildBfsDirectoryList(root, false);
            List<IsoDirNode> svdDirs = BuildBfsDirectoryList(root, true);

            for (int i = 0; i < pvdDirs.Count; i++) pvdDirs[i].PvdPathIndex = (ushort)(i + 1);
            for (int i = 0; i < svdDirs.Count; i++) svdDirs[i].SvdPathIndex = (ushort)(i + 1);

            byte[] pvdPathTableL = BuildPathTableBytes(pvdDirs, false, false, true); // size calculation pass
            byte[] svdPathTableL = BuildPathTableBytes(svdDirs, true, false, true);

            uint pvdPathTableSize = (uint)pvdPathTableL.Length;
            uint svdPathTableSize = (uint)svdPathTableL.Length;

            uint pvdPathTableSectors = BytesToSectors(pvdPathTableSize);
            uint svdPathTableSectors = BytesToSectors(svdPathTableSize);

            // 3. Calculate directory record byte sizes
            for (int i = 0; i < pvdDirs.Count; i++)
            {
                pvdDirs[i].PvdByteSize = CalculateDirectoryByteSize(pvdDirs[i], false);
            }
            for (int i = 0; i < svdDirs.Count; i++)
            {
                svdDirs[i].SvdByteSize = CalculateDirectoryByteSize(svdDirs[i], true);
            }

            // 4. Assign LBAs sequentially
            // LBA 0..15: System Area, 16: PVD, 17: SVD, 18: Terminator
            ulong currentLba = 19;

            uint pvdLTableLba = CheckLba32(currentLba);
            currentLba += pvdPathTableSectors;

            uint pvdMTableLba = CheckLba32(currentLba);
            currentLba += pvdPathTableSectors;

            uint svdLTableLba = CheckLba32(currentLba);
            currentLba += svdPathTableSectors;

            uint svdMTableLba = CheckLba32(currentLba);
            currentLba += svdPathTableSectors;

            for (int i = 0; i < pvdDirs.Count; i++)
            {
                pvdDirs[i].PvdLba = CheckLba32(currentLba);
                currentLba += BytesToSectors(pvdDirs[i].PvdByteSize);
            }

            for (int i = 0; i < svdDirs.Count; i++)
            {
                svdDirs[i].SvdLba = CheckLba32(currentLba);
                currentLba += BytesToSectors(svdDirs[i].SvdByteSize);
            }

            for (int i = 0; i < allFiles.Count; i++)
            {
                IsoFileNode f = allFiles[i];
                if (f.Size <= 0)
                {
                    f.StartLba = 0;
                }
                else
                {
                    f.StartLba = CheckLba32(currentLba);
                    currentLba += BytesToSectorsLong(f.Size);
                }
            }

            uint totalSectors = CheckLba32(currentLba);

            // 5. Finalize path tables with actual LBAs
            pvdPathTableL = BuildPathTableBytes(pvdDirs, false, false, false);
            byte[] pvdPathTableM = BuildPathTableBytes(pvdDirs, false, true, false);
            svdPathTableL = BuildPathTableBytes(svdDirs, true, false, false);
            byte[] svdPathTableM = BuildPathTableBytes(svdDirs, true, true, false);

            DateTime now = DateTime.Now;
            string safeLabel = string.IsNullOrWhiteSpace(volumeLabel)
                ? Path.GetFileName(sourceDir.TrimEnd('\\'))
                : volumeLabel;

            byte[] pvdSector = BuildVolumeDescriptor(
                false, safeLabel, totalSectors,
                pvdPathTableSize, pvdLTableLba, pvdMTableLba,
                root, now);

            byte[] svdSector = BuildVolumeDescriptor(
                true, safeLabel, totalSectors,
                svdPathTableSize, svdLTableLba, svdMTableLba,
                root, now);

            byte[] terminatorSector = new byte[SectorSize];
            terminatorSector[0] = 255;
            WriteAscii(terminatorSector, 1, "CD001", 5);
            terminatorSector[6] = 1;

            // 6. Stream everything sequentially into a temporary file, then atomically rename to .iso
            string tempPath = destIsoPath + ".tmp";
            bool succeeded = false;
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }

                byte[] ioBuffer = new byte[StreamBufferSize];
                byte[] zeroSector = new byte[SectorSize];

                using (FileStream fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize))
                {
                    // System Area (16 sectors of zeros)
                    for (int s = 0; s < 16; s++)
                    {
                        fs.Write(zeroSector, 0, SectorSize);
                    }

                    // Volume Descriptors
                    fs.Write(pvdSector, 0, SectorSize);
                    fs.Write(svdSector, 0, SectorSize);
                    fs.Write(terminatorSector, 0, SectorSize);

                    // Path Tables
                    WritePaddedBytes(fs, pvdPathTableL, zeroSector);
                    WritePaddedBytes(fs, pvdPathTableM, zeroSector);
                    WritePaddedBytes(fs, svdPathTableL, zeroSector);
                    WritePaddedBytes(fs, svdPathTableM, zeroSector);

                    // PVD Directory Records
                    for (int i = 0; i < pvdDirs.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        byte[] dirBytes = BuildDirectoryBytes(pvdDirs[i], false);
                        fs.Write(dirBytes, 0, dirBytes.Length);
                    }

                    // SVD Directory Records
                    for (int i = 0; i < svdDirs.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        byte[] dirBytes = BuildDirectoryBytes(svdDirs[i], true);
                        fs.Write(dirBytes, 0, dirBytes.Length);
                    }

                    // File Data Extents (sequential streaming write)
                    for (int i = 0; i < allFiles.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        IsoFileNode file = allFiles[i];

                        if (file.Size <= 0)
                        {
                            if (onFileProgress != null) onFileProgress(file.RelativeDisplayPath, 0, true);
                            continue;
                        }

                        long remaining = file.Size;
                        using (FileStream srcFs = new FileStream(
                            file.FullPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete,
                            StreamBufferSize,
                            FileOptions.SequentialScan))
                        {
                            while (remaining > 0)
                            {
                                token.ThrowIfCancellationRequested();
                                int toRead = remaining < ioBuffer.Length ? (int)remaining : ioBuffer.Length;
                                int read = srcFs.Read(ioBuffer, 0, toRead);
                                if (read <= 0)
                                {
                                    // File shrank during backup: zero-pad remaining planned bytes to keep LBA layout valid
                                    while (remaining > 0)
                                    {
                                        int padChunk = remaining < SectorSize ? (int)remaining : SectorSize;
                                        fs.Write(zeroSector, 0, padChunk);
                                        remaining -= padChunk;
                                        if (onFileProgress != null) onFileProgress(file.RelativeDisplayPath, padChunk, false);
                                    }
                                    break;
                                }

                                fs.Write(ioBuffer, 0, read);
                                remaining -= read;
                                if (onFileProgress != null) onFileProgress(file.RelativeDisplayPath, read, false);
                            }
                        }

                        // Pad file extent to 2048-byte sector boundary
                        int mod = (int)(file.Size % SectorSize);
                        if (mod != 0)
                        {
                            fs.Write(zeroSector, 0, SectorSize - mod);
                        }

                        if (onFileProgress != null) onFileProgress(file.RelativeDisplayPath, 0, true);
                    }

                    fs.Flush();
                }

                token.ThrowIfCancellationRequested();

                if (File.Exists(destIsoPath))
                {
                    File.Delete(destIsoPath);
                }
                File.Move(tempPath, destIsoPath);
                succeeded = true;
            }
            finally
            {
                if (!succeeded)
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch { }
                }
            }
        }

        private static IsoDirNode BuildDirectoryTree(
            string dirPath,
            IsoDirNode parent,
            string displayPrefix,
            CancellationToken token,
            List<IsoFileNode> allFiles,
            ref int dirCount)
        {
            token.ThrowIfCancellationRequested();
            dirCount++;

            DirectoryInfo dirInfo = new DirectoryInfo(dirPath);
            IsoDirNode node = new IsoDirNode
            {
                FullPath = dirPath,
                OriginalName = parent == null ? "" : dirInfo.Name,
                Parent = parent,
                LastWriteTime = SafeLastWriteTime(dirInfo)
            };

            if (parent == null)
            {
                node.PvdName = "";
                node.PvdNameBytes = new byte[] { 0x00 };
                node.SvdName = "";
                node.SvdNameBytes = new byte[] { 0x00 };
            }

            // Track unique identifiers within this directory (separately for PVD and SVD)
            HashSet<string> usedPvdNames = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> usedSvdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] subDirs = Directory.GetDirectories(dirPath);
            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < subDirs.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                string subPath = subDirs[i];
                string subName = Path.GetFileName(subPath);
                string nextPrefix = string.IsNullOrEmpty(displayPrefix) ? subName : (displayPrefix + "\\" + subName);

                IsoDirNode childDir = BuildDirectoryTree(subPath, node, nextPrefix, token, allFiles, ref dirCount);

                childDir.PvdName = MakeUniquePvdName(subName, true, usedPvdNames);
                childDir.PvdNameBytes = Encoding.ASCII.GetBytes(childDir.PvdName);

                childDir.SvdName = MakeUniqueJolietName(subName, true, usedSvdNames);
                childDir.SvdNameBytes = Encoding.BigEndianUnicode.GetBytes(childDir.SvdName);

                node.SubDirs.Add(childDir);
            }

            string[] files = Directory.GetFiles(dirPath);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                string filePath = files[i];
                FileInfo fi = new FileInfo(filePath);
                string fileName = fi.Name;

                string pvdId = MakeUniquePvdName(fileName, false, usedPvdNames) + ";1";
                string svdId = MakeUniqueJolietName(fileName, false, usedSvdNames) + ";1";

                IsoFileNode fileNode = new IsoFileNode
                {
                    FullPath = filePath,
                    OriginalName = fileName,
                    RelativeDisplayPath = string.IsNullOrEmpty(displayPrefix) ? fileName : (displayPrefix + "\\" + fileName),
                    Size = fi.Length,
                    LastWriteTime = SafeLastWriteTime(fi),
                    PvdNameBytes = Encoding.ASCII.GetBytes(pvdId),
                    SvdNameBytes = Encoding.BigEndianUnicode.GetBytes(svdId)
                };

                node.Files.Add(fileNode);
                allFiles.Add(fileNode);
            }

            return node;
        }

        private static List<IsoDirNode> BuildBfsDirectoryList(IsoDirNode root, bool isJoliet)
        {
            List<IsoDirNode> list = new List<IsoDirNode>();
            Queue<IsoDirNode> queue = new Queue<IsoDirNode>();
            queue.Enqueue(root);

            while (queue.Count > 0)
            {
                IsoDirNode cur = queue.Dequeue();
                list.Add(cur);

                if (cur.SubDirs.Count > 0)
                {
                    List<IsoDirNode> sorted = new List<IsoDirNode>(cur.SubDirs);
                    sorted.Sort(delegate(IsoDirNode a, IsoDirNode b)
                    {
                        return CompareBytes(
                            isJoliet ? a.SvdNameBytes : a.PvdNameBytes,
                            isJoliet ? b.SvdNameBytes : b.PvdNameBytes);
                    });

                    for (int i = 0; i < sorted.Count; i++)
                    {
                        queue.Enqueue(sorted[i]);
                    }
                }
            }

            return list;
        }

        private static byte[] BuildPathTableBytes(List<IsoDirNode> dirs, bool isJoliet, bool bigEndian, bool sizeOnlyPass)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                for (int i = 0; i < dirs.Count; i++)
                {
                    IsoDirNode d = dirs[i];
                    byte[] idBytes = isJoliet ? d.SvdNameBytes : d.PvdNameBytes;
                    if (idBytes == null || idBytes.Length == 0) idBytes = new byte[] { 0x00 };

                    uint lba = sizeOnlyPass ? 0u : (isJoliet ? d.SvdLba : d.PvdLba);
                    ushort parentIdx = 1;
                    if (d.Parent != null)
                    {
                        parentIdx = isJoliet ? d.Parent.SvdPathIndex : d.Parent.PvdPathIndex;
                    }

                    ms.WriteByte((byte)idBytes.Length);
                    ms.WriteByte(0); // Extended attribute record length
                    WriteUInt32(ms, lba, bigEndian);
                    WriteUInt16(ms, parentIdx, bigEndian);
                    ms.Write(idBytes, 0, idBytes.Length);
                    if ((idBytes.Length & 1) == 1)
                    {
                        ms.WriteByte(0);
                    }
                }
                return ms.ToArray();
            }
        }

        private static List<DirRecordEntry> CollectDirectoryEntries(IsoDirNode dir, bool isJoliet, bool sizeOnly)
        {
            List<DirRecordEntry> entries = new List<DirRecordEntry>();

            // "." entry
            entries.Add(new DirRecordEntry
            {
                IsDirectory = true,
                IdentifierBytes = new byte[] { 0x00 },
                Lba = sizeOnly ? 0u : (isJoliet ? dir.SvdLba : dir.PvdLba),
                ByteLength = sizeOnly ? 0u : (isJoliet ? dir.SvdByteSize : dir.PvdByteSize),
                Timestamp = dir.LastWriteTime,
                Flags = 0x02
            });

            // ".." entry
            IsoDirNode parent = dir.Parent ?? dir;
            entries.Add(new DirRecordEntry
            {
                IsDirectory = true,
                IdentifierBytes = new byte[] { 0x01 },
                Lba = sizeOnly ? 0u : (isJoliet ? parent.SvdLba : parent.PvdLba),
                ByteLength = sizeOnly ? 0u : (isJoliet ? parent.SvdByteSize : parent.PvdByteSize),
                Timestamp = parent.LastWriteTime,
                Flags = 0x02
            });

            // Collect children and sort strictly by unsigned identifier byte order
            List<DirRecordEntry> children = new List<DirRecordEntry>();

            for (int i = 0; i < dir.SubDirs.Count; i++)
            {
                IsoDirNode sub = dir.SubDirs[i];
                children.Add(new DirRecordEntry
                {
                    IsDirectory = true,
                    IdentifierBytes = isJoliet ? sub.SvdNameBytes : sub.PvdNameBytes,
                    Lba = sizeOnly ? 0u : (isJoliet ? sub.SvdLba : sub.PvdLba),
                    ByteLength = sizeOnly ? 0u : (isJoliet ? sub.SvdByteSize : sub.PvdByteSize),
                    Timestamp = sub.LastWriteTime,
                    Flags = 0x02
                });
            }

            for (int i = 0; i < dir.Files.Count; i++)
            {
                IsoFileNode f = dir.Files[i];
                byte[] idBytes = isJoliet ? f.SvdNameBytes : f.PvdNameBytes;

                if (f.Size <= MaxExtentBytes)
                {
                    children.Add(new DirRecordEntry
                    {
                        IsDirectory = false,
                        IdentifierBytes = idBytes,
                        Lba = sizeOnly ? 0u : f.StartLba,
                        ByteLength = (uint)f.Size,
                        Timestamp = f.LastWriteTime,
                        Flags = 0x00
                    });
                }
                else
                {
                    // Multi-extent file (> ~4GB): emit consecutive directory records with bit 7 (0x80) on non-final extents
                    long remaining = f.Size;
                    ulong extentLba = sizeOnly ? 0UL : f.StartLba;
                    while (remaining > 0)
                    {
                        long chunk = remaining > MaxExtentBytes ? MaxExtentBytes : remaining;
                        bool hasMore = remaining > MaxExtentBytes;
                        children.Add(new DirRecordEntry
                        {
                            IsDirectory = false,
                            IdentifierBytes = idBytes,
                            Lba = sizeOnly ? 0u : CheckLba32(extentLba),
                            ByteLength = (uint)chunk,
                            Timestamp = f.LastWriteTime,
                            Flags = hasMore ? (byte)0x80 : (byte)0x00
                        });
                        remaining -= chunk;
                        extentLba += BytesToSectorsLong(chunk);
                    }
                }
            }

            // Stable sort: preserves multi-extent chunk order for identical identifier bytes
            StableSortEntries(children);

            for (int i = 0; i < children.Count; i++)
            {
                entries.Add(children[i]);
            }

            return entries;
        }

        private static uint CalculateDirectoryByteSize(IsoDirNode dir, bool isJoliet)
        {
            List<DirRecordEntry> entries = CollectDirectoryEntries(dir, isJoliet, true);
            int sectorOffset = 0;
            int totalBytes = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                int recLen = GetDirectoryRecordLength(entries[i].IdentifierBytes.Length);
                if (sectorOffset + recLen > SectorSize)
                {
                    int pad = SectorSize - sectorOffset;
                    totalBytes += pad;
                    sectorOffset = 0;
                }
                totalBytes += recLen;
                sectorOffset += recLen;
            }

            if (totalBytes == 0)
            {
                return SectorSize;
            }

            int rem = totalBytes % SectorSize;
            if (rem != 0)
            {
                totalBytes += (SectorSize - rem);
            }
            return (uint)totalBytes;
        }

        private static byte[] BuildDirectoryBytes(IsoDirNode dir, bool isJoliet)
        {
            List<DirRecordEntry> entries = CollectDirectoryEntries(dir, isJoliet, false);
            int expectedSize = (int)(isJoliet ? dir.SvdByteSize : dir.PvdByteSize);
            byte[] buffer = new byte[expectedSize];

            int pos = 0;
            int sectorOffset = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                DirRecordEntry e = entries[i];
                int recLen = GetDirectoryRecordLength(e.IdentifierBytes.Length);
                if (sectorOffset + recLen > SectorSize)
                {
                    int pad = SectorSize - sectorOffset;
                    pos += pad;
                    sectorOffset = 0;
                }

                WriteDirectoryRecord(buffer, pos, e);
                pos += recLen;
                sectorOffset += recLen;
            }

            return buffer;
        }

        private static int GetDirectoryRecordLength(int identifierByteLength)
        {
            int len = 33 + identifierByteLength;
            if ((identifierByteLength & 1) == 0) len += 1; // Pad byte if File Identifier length is even
            return len;
        }

        private static void WriteDirectoryRecord(byte[] buf, int offset, DirRecordEntry e)
        {
            int recLen = GetDirectoryRecordLength(e.IdentifierBytes.Length);
            buf[offset + 0] = (byte)recLen;
            buf[offset + 1] = 0; // Extended attribute record length
            WriteBothEndianUInt32(buf, offset + 2, e.Lba);
            WriteBothEndianUInt32(buf, offset + 10, e.ByteLength);
            WriteDirTimestamp(buf, offset + 18, e.Timestamp);
            buf[offset + 25] = e.Flags;
            buf[offset + 26] = 0; // File unit size
            buf[offset + 27] = 0; // Interleave gap size
            WriteBothEndianUInt16(buf, offset + 28, 1); // Volume sequence number
            buf[offset + 32] = (byte)e.IdentifierBytes.Length;
            Buffer.BlockCopy(e.IdentifierBytes, 0, buf, offset + 33, e.IdentifierBytes.Length);
        }

        private static byte[] BuildVolumeDescriptor(
            bool isJoliet,
            string volumeLabel,
            uint volumeSpaceSize,
            uint pathTableSize,
            uint lPathTableLba,
            uint mPathTableLba,
            IsoDirNode root,
            DateTime now)
        {
            byte[] sec = new byte[SectorSize];
            sec[0] = isJoliet ? (byte)2 : (byte)1;
            WriteAscii(sec, 1, "CD001", 5);
            sec[6] = 1; // Volume Descriptor Version
            sec[7] = 0; // Unused / Volume Flags

            if (isJoliet)
            {
                WriteJolietPadded(sec, 8, "WINDOWS", 32);
                WriteJolietPadded(sec, 40, SanitizeJolietVolumeLabel(volumeLabel), 32);
                // Escape sequence for UCS-2 Level 3: "%/E"
                sec[88] = 0x25;
                sec[89] = 0x2F;
                sec[90] = 0x45;
            }
            else
            {
                WriteAsciiSpacePadded(sec, 8, "WINDOWS", 32);
                WriteAsciiSpacePadded(sec, 40, SanitizePvdVolumeLabel(volumeLabel), 32);
            }

            WriteBothEndianUInt32(sec, 80, volumeSpaceSize);
            WriteBothEndianUInt16(sec, 120, 1); // Volume Set Size
            WriteBothEndianUInt16(sec, 124, 1); // Volume Sequence Number
            WriteBothEndianUInt16(sec, 128, SectorSize); // Logical Block Size
            WriteBothEndianUInt32(sec, 132, pathTableSize);
            WriteUInt32LE(sec, 140, lPathTableLba);
            WriteUInt32LE(sec, 144, 0);
            WriteUInt32BE(sec, 148, mPathTableLba);
            WriteUInt32BE(sec, 152, 0);

            // Root Directory Record (34 bytes at offset 156)
            DirRecordEntry rootEntry = new DirRecordEntry
            {
                IsDirectory = true,
                IdentifierBytes = new byte[] { 0x00 },
                Lba = isJoliet ? root.SvdLba : root.PvdLba,
                ByteLength = isJoliet ? root.SvdByteSize : root.PvdByteSize,
                Timestamp = root.LastWriteTime,
                Flags = 0x02
            };
            WriteDirectoryRecord(sec, 156, rootEntry);

            if (isJoliet)
            {
                WriteJolietPadded(sec, 190, "", 128); // Volume Set Identifier
                WriteJolietPadded(sec, 318, "DualPaneFinder", 128); // Publisher
                WriteJolietPadded(sec, 446, "DualPaneFinder", 128); // Data Preparer
                WriteJolietPadded(sec, 574, "DualPaneFinder ISO Writer", 128); // Application
                WriteJolietPadded(sec, 702, "", 37);
                WriteJolietPadded(sec, 739, "", 37);
                WriteJolietPadded(sec, 776, "", 37);
            }
            else
            {
                WriteAsciiSpacePadded(sec, 190, "", 128);
                WriteAsciiSpacePadded(sec, 318, "DUALPANEFINDER", 128);
                WriteAsciiSpacePadded(sec, 446, "DUALPANEFINDER", 128);
                WriteAsciiSpacePadded(sec, 574, "DUALPANEFINDER ISO WRITER", 128);
                WriteAsciiSpacePadded(sec, 702, "", 37);
                WriteAsciiSpacePadded(sec, 739, "", 37);
                WriteAsciiSpacePadded(sec, 776, "", 37);
            }

            WriteDecTimestamp(sec, 813, now);  // Volume Creation
            WriteDecTimestamp(sec, 830, now);  // Volume Modification
            WriteZeroDecTimestamp(sec, 847);   // Volume Expiration (unspecified)
            WriteDecTimestamp(sec, 864, now);  // Volume Effective

            sec[881] = 1; // File Structure Version
            return sec;
        }

        private static string MakeUniquePvdName(string rawName, bool isDirectory, HashSet<string> used)
        {
            // Keep strict ISO 9660 d-characters (A-Z, 0-9, _) with safe length <= 28 (plus optional ext)
            string baseName;
            string ext = "";
            if (!isDirectory)
            {
                int dot = rawName.LastIndexOf('.');
                if (dot > 0 && dot < rawName.Length - 1)
                {
                    baseName = SanitizeDChars(rawName.Substring(0, dot));
                    ext = SanitizeDChars(rawName.Substring(dot + 1));
                    if (ext.Length > 8) ext = ext.Substring(0, 8);
                }
                else
                {
                    baseName = SanitizeDChars(rawName);
                }
            }
            else
            {
                baseName = SanitizeDChars(rawName);
            }

            if (string.IsNullOrEmpty(baseName)) baseName = isDirectory ? "DIR" : "FILE";
            int maxBase = isDirectory ? 30 : (string.IsNullOrEmpty(ext) ? 28 : (27 - ext.Length));
            if (maxBase < 1) maxBase = 1;
            if (baseName.Length > maxBase) baseName = baseName.Substring(0, maxBase);

            string candidate = string.IsNullOrEmpty(ext) ? baseName : (baseName + "." + ext);
            if (used.Add(candidate)) return candidate;

            for (int n = 1; n < 1000000; n++)
            {
                string suffix = "_" + n.ToString();
                int trimLen = Math.Max(1, maxBase - suffix.Length);
                string trimmed = baseName.Length > trimLen ? baseName.Substring(0, trimLen) : baseName;
                string alt = string.IsNullOrEmpty(ext) ? (trimmed + suffix) : (trimmed + suffix + "." + ext);
                if (used.Add(alt)) return alt;
            }
            throw new InvalidOperationException("ISO 9660 고유 파일명을 생성할 수 없습니다: " + rawName);
        }

        private static string MakeUniqueJolietName(string rawName, bool isDirectory, HashSet<string> used)
        {
            // Strip characters disallowed in Joliet (* / : ; ? \)
            StringBuilder sb = new StringBuilder(rawName.Length);
            for (int i = 0; i < rawName.Length; i++)
            {
                char c = rawName[i];
                if (c == '*' || c == '/' || c == ':' || c == ';' || c == '?' || c == '\\' || c < 0x20)
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(c);
                }
            }

            string clean = sb.ToString();
            if (string.IsNullOrEmpty(clean)) clean = isDirectory ? "Folder" : "File";

            if (clean.Length <= MaxJolietNameChars && used.Add(clean))
            {
                return clean;
            }

            string ext = "";
            string stem = clean;
            if (!isDirectory)
            {
                int dot = clean.LastIndexOf('.');
                if (dot > 0 && dot < clean.Length - 1)
                {
                    string maybeExt = clean.Substring(dot);
                    if (maybeExt.Length <= 20)
                    {
                        ext = maybeExt;
                        stem = clean.Substring(0, dot);
                    }
                }
            }

            int maxStem = Math.Max(1, MaxJolietNameChars - ext.Length);
            string baseTrunc = stem.Length > maxStem ? stem.Substring(0, maxStem) : stem;
            string firstCandidate = baseTrunc + ext;
            if (used.Add(firstCandidate)) return firstCandidate;

            for (int n = 1; n < 1000000; n++)
            {
                string suffix = "~" + n.ToString();
                int keep = Math.Max(1, MaxJolietNameChars - ext.Length - suffix.Length);
                string trimmed = stem.Length > keep ? stem.Substring(0, keep) : stem;
                string alt = trimmed + suffix + ext;
                if (used.Add(alt)) return alt;
            }
            throw new InvalidOperationException("Joliet 고유 파일명을 생성할 수 없습니다: " + rawName);
        }

        private static string SanitizeDChars(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            StringBuilder sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char c = char.ToUpperInvariant(input[i]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')
                {
                    sb.Append(c);
                }
                else if (c == ' ' || c == '-' || c == '.')
                {
                    sb.Append('_');
                }
            }
            return sb.ToString().Trim('_');
        }

        private static string SanitizePvdVolumeLabel(string label)
        {
            string s = SanitizeDChars(label);
            if (string.IsNullOrEmpty(s)) s = "BACKUP";
            if (s.Length > 32) s = s.Substring(0, 32);
            return s;
        }

        private static string SanitizeJolietVolumeLabel(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return "BACKUP";
            string s = label.Trim();
            // Joliet volume identifier holds at most 16 UTF-16BE characters (32 bytes)
            if (s.Length > 16) s = s.Substring(0, 16);
            return s;
        }

        private static void WritePaddedBytes(FileStream fs, byte[] data, byte[] zeroSector)
        {
            if (data == null || data.Length == 0) return;
            fs.Write(data, 0, data.Length);
            int mod = data.Length % SectorSize;
            if (mod != 0)
            {
                fs.Write(zeroSector, 0, SectorSize - mod);
            }
        }

        private static void WriteAscii(byte[] buf, int offset, string text, int length)
        {
            for (int i = 0; i < length; i++)
            {
                buf[offset + i] = i < text.Length ? (byte)(text[i] & 0x7F) : (byte)0;
            }
        }

        private static void WriteAsciiSpacePadded(byte[] buf, int offset, string text, int length)
        {
            string s = text ?? "";
            for (int i = 0; i < length; i++)
            {
                buf[offset + i] = i < s.Length ? (byte)(s[i] & 0x7F) : (byte)' ';
            }
        }

        private static void WriteJolietPadded(byte[] buf, int offset, string text, int byteLength)
        {
            string s = text ?? "";
            int charSlots = byteLength / 2;
            for (int i = 0; i < charSlots; i++)
            {
                char ch = i < s.Length ? s[i] : ' ';
                buf[offset + i * 2] = (byte)((ch >> 8) & 0xFF);
                buf[offset + i * 2 + 1] = (byte)(ch & 0xFF);
            }
            if ((byteLength & 1) == 1)
            {
                buf[offset + byteLength - 1] = 0x00;
            }
        }

        private static void WriteDirTimestamp(byte[] buf, int offset, DateTime dt)
        {
            int year = dt.Year - 1900;
            if (year < 0) year = 0;
            if (year > 255) year = 255;

            buf[offset + 0] = (byte)year;
            buf[offset + 1] = (byte)dt.Month;
            buf[offset + 2] = (byte)dt.Day;
            buf[offset + 3] = (byte)dt.Hour;
            buf[offset + 4] = (byte)dt.Minute;
            buf[offset + 5] = (byte)dt.Second;
            buf[offset + 6] = GetGmtOffsetQuarterHours(dt);
        }

        private static void WriteDecTimestamp(byte[] buf, int offset, DateTime dt)
        {
            string s = dt.ToString("yyyyMMddHHmmss") + "00";
            for (int i = 0; i < 16; i++)
            {
                buf[offset + i] = (byte)s[i];
            }
            buf[offset + 16] = GetGmtOffsetQuarterHours(dt);
        }

        private static void WriteZeroDecTimestamp(byte[] buf, int offset)
        {
            for (int i = 0; i < 16; i++)
            {
                buf[offset + i] = (byte)'0';
            }
            buf[offset + 16] = 0;
        }

        private static byte GetGmtOffsetQuarterHours(DateTime dt)
        {
            try
            {
                TimeSpan tz = TimeZoneInfo.Local.GetUtcOffset(dt);
                int q = (int)(tz.TotalMinutes / 15.0);
                if (q < -48) q = -48;
                if (q > 52) q = 52;
                return unchecked((byte)(sbyte)q);
            }
            catch
            {
                return 0;
            }
        }

        private static DateTime SafeLastWriteTime(FileSystemInfo fsi)
        {
            try
            {
                DateTime dt = fsi.LastWriteTime;
                if (dt.Year >= 1900 && dt.Year <= 2155) return dt;
            }
            catch { }
            return DateTime.Now;
        }

        private static void WriteUInt16(Stream s, ushort val, bool bigEndian)
        {
            if (bigEndian)
            {
                s.WriteByte((byte)((val >> 8) & 0xFF));
                s.WriteByte((byte)(val & 0xFF));
            }
            else
            {
                s.WriteByte((byte)(val & 0xFF));
                s.WriteByte((byte)((val >> 8) & 0xFF));
            }
        }

        private static void WriteUInt32(Stream s, uint val, bool bigEndian)
        {
            if (bigEndian)
            {
                s.WriteByte((byte)((val >> 24) & 0xFF));
                s.WriteByte((byte)((val >> 16) & 0xFF));
                s.WriteByte((byte)((val >> 8) & 0xFF));
                s.WriteByte((byte)(val & 0xFF));
            }
            else
            {
                s.WriteByte((byte)(val & 0xFF));
                s.WriteByte((byte)((val >> 8) & 0xFF));
                s.WriteByte((byte)((val >> 16) & 0xFF));
                s.WriteByte((byte)((val >> 24) & 0xFF));
            }
        }

        private static void WriteBothEndianUInt16(byte[] buf, int offset, ushort val)
        {
            buf[offset + 0] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = (byte)((val >> 8) & 0xFF);
            buf[offset + 3] = (byte)(val & 0xFF);
        }

        private static void WriteBothEndianUInt32(byte[] buf, int offset, uint val)
        {
            WriteUInt32LE(buf, offset, val);
            WriteUInt32BE(buf, offset + 4, val);
        }

        private static void WriteUInt32LE(byte[] buf, int offset, uint val)
        {
            buf[offset + 0] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = (byte)((val >> 16) & 0xFF);
            buf[offset + 3] = (byte)((val >> 24) & 0xFF);
        }

        private static void WriteUInt32BE(byte[] buf, int offset, uint val)
        {
            buf[offset + 0] = (byte)((val >> 24) & 0xFF);
            buf[offset + 1] = (byte)((val >> 16) & 0xFF);
            buf[offset + 2] = (byte)((val >> 8) & 0xFF);
            buf[offset + 3] = (byte)(val & 0xFF);
        }

        private static uint BytesToSectors(uint bytes)
        {
            if (bytes == 0) return 0;
            return (uint)(((ulong)bytes + SectorSize - 1UL) / SectorSize);
        }

        private static ulong BytesToSectorsLong(long bytes)
        {
            if (bytes <= 0) return 0;
            return ((ulong)bytes + SectorSize - 1UL) / SectorSize;
        }

        private static uint CheckLba32(ulong lba)
        {
            if (lba > uint.MaxValue)
                throw new InvalidOperationException("ISO 이미지 크기가 최대 한계(8TB)를 초과했습니다.");
            return (uint)lba;
        }

        private static int CompareBytes(byte[] a, byte[] b)
        {
            int minLen = Math.Min(a.Length, b.Length);
            for (int i = 0; i < minLen; i++)
            {
                if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
            }
            if (a.Length == b.Length) return 0;
            return a.Length < b.Length ? -1 : 1;
        }

        private static void StableSortEntries(List<DirRecordEntry> list)
        {
            // Merge sort preserves relative order of consecutive multi-extent chunks for the same file
            if (list.Count <= 1) return;
            DirRecordEntry[] arr = list.ToArray();
            DirRecordEntry[] aux = new DirRecordEntry[arr.Length];
            MergeSort(arr, aux, 0, arr.Length - 1);
            for (int i = 0; i < arr.Length; i++) list[i] = arr[i];
        }

        private static void MergeSort(DirRecordEntry[] arr, DirRecordEntry[] aux, int left, int right)
        {
            if (left >= right) return;
            int mid = left + ((right - left) >> 1);
            MergeSort(arr, aux, left, mid);
            MergeSort(arr, aux, mid + 1, right);
            int i = left, j = mid + 1, k = left;
            while (i <= mid && j <= right)
            {
                if (CompareBytes(arr[i].IdentifierBytes, arr[j].IdentifierBytes) <= 0)
                {
                    aux[k++] = arr[i++];
                }
                else
                {
                    aux[k++] = arr[j++];
                }
            }
            while (i <= mid) aux[k++] = arr[i++];
            while (j <= right) aux[k++] = arr[j++];
            for (int p = left; p <= right; p++) arr[p] = aux[p];
        }
    }
}
