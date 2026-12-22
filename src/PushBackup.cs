using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

internal sealed class BackupModEntry
{
    public string ModName;
    public string FileName;
    public string ServerVersion;
    public string BackupFile;
    public string Sha256;
    public long Bytes;
}

internal sealed class PushBackupInfo
{
    public string Id;
    public string ServerId;
    public string ServerName;
    public string BaseUrl;
    public string Created;
    public string Dir;
    public int TargetSlot;
    public bool SlotWasOccupied;
    public string SavegameBackupFile;
    public string SavegameSha256;
    public long SavegameBytes;
    public bool WasOnline;
    public int PreviousActiveSlot;
    public List<string> PreviousActiveMods = new List<string>();
    public List<string> PreviousActiveDlcs = new List<string>();
    public List<BackupModEntry> ReplacedMods = new List<BackupModEntry>();
    public List<string> DeletedMods = new List<string>();
    public List<string> UploadedNewMods = new List<string>();
    public bool Mutated;
    public bool Completed;
    public bool Restored;
    public string FailedStep;
    public string FailureMessage;
}

internal static class PushBackup
{
    private const string MetaFileName = "backup.json";

    public static string BackupsRoot
    {
        get { return Path.Combine(AppEnv.DataDir, "backups"); }
    }

    public static string CreateDir(string serverId)
    {
        string id = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "_" + serverId + "_" + Guid.NewGuid().ToString("N").Substring(0, 4);
        string dir = Path.Combine(BackupsRoot, id);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
            {
                if ((c & 1u) != 0u) c = 0xEDB88320u ^ (c >> 1);
                else c >>= 1;
            }
            table[i] = c;
        }
        return table;
    }

    private static uint UpdateCrc32(uint crc, byte[] buffer, int count)
    {
        uint c = crc;
        for (int i = 0; i < count; i++)
            c = CrcTable[(c ^ buffer[i]) & 0xFFu] ^ (c >> 8);
        return c;
    }

    private static List<uint> ReadCentralDirectoryCrcs(string path)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (BinaryReader br = new BinaryReader(fs))
        {
            long fileLen = fs.Length;
            if (fileLen < 22) throw new InvalidDataException("ZIP too short");

            int searchLen = (int)Math.Min(fileLen, 65557L);
            long searchStart = fileLen - searchLen;
            fs.Position = searchStart;
            byte[] tail = br.ReadBytes(searchLen);

            int eocdPos = -1;
            for (int i = tail.Length - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                {
                    int commentLen = tail[i + 20] | (tail[i + 21] << 8);
                    if (i + 22 + commentLen == tail.Length) { eocdPos = i; break; }
                }
            }
            if (eocdPos < 0) throw new InvalidDataException("ZIP EOCD not found");

            long entryCount = BitConverter.ToUInt16(tail, eocdPos + 10);
            long cdOffset = BitConverter.ToUInt32(tail, eocdPos + 16);

            if (entryCount == 0xFFFF || cdOffset == 0xFFFFFFFFL)
            {
                long locPos = searchStart + eocdPos - 20;
                if (locPos < 0) throw new InvalidDataException("ZIP64 locator missing");
                fs.Position = locPos;
                if (br.ReadUInt32() != 0x07064b50u) throw new InvalidDataException("ZIP64 locator invalid");
                br.ReadUInt32();
                long z64Offset = br.ReadInt64();
                br.ReadUInt32();
                if (z64Offset < 0 || z64Offset + 56 > fileLen) throw new InvalidDataException("ZIP64 EOCD offset invalid");
                fs.Position = z64Offset;
                if (br.ReadUInt32() != 0x06064b50u) throw new InvalidDataException("ZIP64 EOCD invalid");
                fs.Position = z64Offset + 32;
                entryCount = br.ReadInt64();
                br.ReadInt64();
                cdOffset = br.ReadInt64();
            }

            if (entryCount < 0 || cdOffset < 0 || cdOffset > fileLen)
                throw new InvalidDataException("ZIP CD header invalid");

            fs.Position = cdOffset;
            List<uint> crcs = new List<uint>((int)Math.Min(entryCount, 4096));
            for (long i = 0; i < entryCount; i++)
            {
                if (fs.Position + 46 > fileLen) throw new InvalidDataException("ZIP CD truncated");
                uint sig = br.ReadUInt32();
                if (sig != 0x02014b50u) throw new InvalidDataException("ZIP CD signature invalid");
                fs.Position += 12; // version made/needed, flags, method, time, date
                uint crc = br.ReadUInt32();
                fs.Position += 8;  // compressed size, uncompressed size
                int nameLen = br.ReadUInt16();
                int extraLen = br.ReadUInt16();
                int commentLen = br.ReadUInt16();
                fs.Position += 12 + nameLen + extraLen + commentLen;
                crcs.Add(crc);
            }
            return crcs;
        }
    }

    public static string VerifyZip(string path, string requiredEntryName, out string sha256)
    {
        sha256 = null;
        string name = Path.GetFileName(path);
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new AppError("backupCorrupt", name);
            long len = new FileInfo(path).Length;
            if (len <= 0)
                throw new AppError("backupCorrupt", name);

            List<uint> expectedCrcs = ReadCentralDirectoryCrcs(path);
            if (expectedCrcs.Count == 0)
                throw new AppError("backupCorrupt", name);

            byte[] hashBytes;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (SHA256 sha = SHA256.Create())
            {
                hashBytes = sha.ComputeHash(fs);
            }
            StringBuilder sb = new StringBuilder(hashBytes.Length * 2);
            for (int i = 0; i < hashBytes.Length; i++)
                sb.Append(hashBytes[i].ToString("x2", CultureInfo.InvariantCulture));
            sha256 = sb.ToString();

            bool foundRequired = string.IsNullOrEmpty(requiredEntryName);
            byte[] buf = new byte[1 << 16];
            using (ZipArchive zip = ZipFile.OpenRead(path))
            {
                if (zip.Entries.Count == 0 || zip.Entries.Count != expectedCrcs.Count)
                    throw new AppError("backupCorrupt", name);
                for (int i = 0; i < zip.Entries.Count; i++)
                {
                    ZipArchiveEntry entry = zip.Entries[i];
                    string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (!foundRequired && string.Equals(norm, requiredEntryName, StringComparison.OrdinalIgnoreCase))
                        foundRequired = true;
                    uint crc = 0xFFFFFFFFu;
                    long total = 0;
                    using (Stream s = entry.Open())
                    {
                        int read;
                        while ((read = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            crc = UpdateCrc32(crc, buf, read);
                            total += read;
                        }
                    }
                    uint actualCrc = ~crc;
                    if (actualCrc != expectedCrcs[i] || total != entry.Length)
                        throw new AppError("backupCorrupt", name);
                }
            }
            if (!foundRequired)
                throw new AppError("backupCorrupt", name);

            return sha256;
        }
        catch (AppError)
        {
            throw;
        }
        catch (Exception)
        {
            throw new AppError("backupCorrupt", name);
        }
    }

    public static void Save(PushBackupInfo info)
    {
        if (info == null || string.IsNullOrEmpty(info.Dir)) return;
        Directory.CreateDirectory(info.Dir);
        string metaPath = Path.Combine(info.Dir, MetaFileName);
        string tmp = metaPath + ".tmp";
        File.WriteAllText(tmp, AppEnv.Json.Serialize(info), new UTF8Encoding(false));
        if (File.Exists(metaPath)) File.Replace(tmp, metaPath, null);
        else File.Move(tmp, metaPath);
    }

    private static PushBackupInfo ReadMeta(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return null;
            PushBackupInfo info = AppEnv.Json.Deserialize<PushBackupInfo>(File.ReadAllText(metaPath, Encoding.UTF8));
            if (info == null) return null;
            if (string.IsNullOrEmpty(info.Dir)) info.Dir = Path.GetDirectoryName(metaPath);
            if (info.PreviousActiveMods == null) info.PreviousActiveMods = new List<string>();
            if (info.PreviousActiveDlcs == null) info.PreviousActiveDlcs = new List<string>();
            if (info.ReplacedMods == null) info.ReplacedMods = new List<BackupModEntry>();
            if (info.DeletedMods == null) info.DeletedMods = new List<string>();
            if (info.UploadedNewMods == null) info.UploadedNewMods = new List<string>();
            return info;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static PushBackupInfo Load(string backupId)
    {
        if (string.IsNullOrEmpty(backupId)) return null;
        if (backupId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || backupId.Contains("..") || backupId.Contains("/") || backupId.Contains("\\"))
            return null;
        string dir = Path.Combine(BackupsRoot, backupId);
        if (!AppEnv.IsInside(dir, BackupsRoot)) return null;
        return ReadMeta(Path.Combine(dir, MetaFileName));
    }

    public static PushBackupInfo PendingFailedForServer(string serverId)
    {
        if (string.IsNullOrEmpty(serverId) || !Directory.Exists(BackupsRoot)) return null;
        PushBackupInfo pending = null;
        string[] dirs;
        try { dirs = Directory.GetDirectories(BackupsRoot); }
        catch (Exception) { return null; }
        foreach (string d in dirs)
        {
            PushBackupInfo info = ReadMeta(Path.Combine(d, MetaFileName));
            if (info == null || !string.Equals(info.ServerId, serverId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!info.Mutated || info.Completed || info.Restored) continue;
            if (pending == null || string.Compare(info.Created ?? "", pending.Created ?? "", StringComparison.Ordinal) < 0)
                pending = info;
        }
        return pending;
    }

    public static PushBackupInfo LatestForServer(string serverId)
    {
        PushBackupInfo pending = PendingFailedForServer(serverId);
        if (pending != null) return pending;
        if (string.IsNullOrEmpty(serverId) || !Directory.Exists(BackupsRoot)) return null;
        PushBackupInfo latest = null;
        string[] dirs;
        try { dirs = Directory.GetDirectories(BackupsRoot); }
        catch (Exception) { return null; }
        foreach (string d in dirs)
        {
            PushBackupInfo info = ReadMeta(Path.Combine(d, MetaFileName));
            if (info == null || !string.Equals(info.ServerId, serverId, StringComparison.OrdinalIgnoreCase)) continue;
            if (latest == null || string.Compare(info.Created ?? "", latest.Created ?? "", StringComparison.Ordinal) > 0)
                latest = info;
        }
        return latest;
    }
}
