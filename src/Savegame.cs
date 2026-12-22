using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;

internal sealed class SavegameMod
{
    public string ModName;
    public string Title;
    public string Version;
    public bool Required;
    public string FileHash;
    public bool IsDlc;
    public bool IsMap;
}

internal sealed class SavegameInfo
{
    public string Path;
    public string FolderName;
    public int SlotNumber;
    public string Name;
    public string MapId;
    public string MapTitle;
    public string MapModName;
    public string SaveDate;
    public long TotalBytes;
    public int FileCount;
    public int SubfolderCount;
    public List<SavegameMod> Mods = new List<SavegameMod>();
}

internal static class Savegame
{
    private static readonly Regex SlotRegex = new Regex(@"^savegame(\d+)$", RegexOptions.IgnoreCase);

    public static List<SavegameInfo> ListLocal()
    {
        List<SavegameInfo> result = new List<SavegameInfo>();
        string docs = AppEnv.GameDocumentsDir;
        if (string.IsNullOrEmpty(docs) || !Directory.Exists(docs)) return result;
        string[] dirs;
        try { dirs = Directory.GetDirectories(docs); }
        catch (Exception) { return result; }
        foreach (string dir in dirs)
        {
            string name = Path.GetFileName(dir);
            if (!SlotRegex.IsMatch(name)) continue;
            if (!File.Exists(System.IO.Path.Combine(dir, "careerSavegame.xml"))) continue;
            try { result.Add(Read(dir)); }
            catch (Exception ex) { AppEnv.Log("Savegame", name + ": " + ex.Message); }
        }
        result.Sort((a, b) => a.SlotNumber.CompareTo(b.SlotNumber));
        return result;
    }

    public static SavegameInfo Read(string dir)
    {
        string norm = AppEnv.NormalizeDir(dir);
        if (string.IsNullOrEmpty(norm) || !Directory.Exists(norm)) throw new AppError("savegameInvalid", dir);
        string career = System.IO.Path.Combine(norm, "careerSavegame.xml");
        if (!File.Exists(career)) throw new AppError("savegameInvalid", norm);

        XmlDocument doc = new XmlDocument();
        try
        {
            doc.Load(career);
        }
        catch (Exception ex)
        {
            throw new AppError("savegameInvalid", norm + ": " + ex.Message);
        }

        SavegameInfo info = new SavegameInfo();
        info.Path = norm;
        info.FolderName = System.IO.Path.GetFileName(norm);
        Match m = SlotRegex.Match(info.FolderName);
        if (m.Success)
        {
            int slot;
            if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot))
                info.SlotNumber = slot;
        }

        info.Name = NodeText(doc, "/careerSavegame/settings/savegameName");
        if (string.IsNullOrEmpty(info.Name)) info.Name = info.FolderName;
        info.MapId = NodeText(doc, "/careerSavegame/settings/mapId");
        info.MapTitle = NodeText(doc, "/careerSavegame/settings/mapTitle");
        info.SaveDate = NodeText(doc, "/careerSavegame/settings/saveDate");

        if (!string.IsNullOrEmpty(info.MapId))
        {
            int dot = info.MapId.IndexOf('.');
            if (dot > 0)
            {
                string prefix = info.MapId.Substring(0, dot).Trim();
                if (prefix.Length > 0) info.MapModName = prefix;
            }
        }

        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        XmlNodeList modNodes = doc.SelectNodes("//mod[@modName]");
        if (modNodes != null)
        {
            foreach (XmlNode node in modNodes)
            {
                if (node.Attributes == null) continue;
                string modName = AttrText(node, "modName");
                if (string.IsNullOrEmpty(modName)) continue;
                if (!seen.Add(modName)) continue;

                SavegameMod sm = new SavegameMod();
                sm.ModName = modName;
                sm.Title = AttrText(node, "title");
                if (string.IsNullOrEmpty(sm.Title)) sm.Title = modName;
                sm.Version = AttrText(node, "version");
                sm.Required = string.Equals(AttrText(node, "required"), "true", StringComparison.OrdinalIgnoreCase);
                sm.FileHash = AttrText(node, "fileHash");
                if (string.IsNullOrEmpty(sm.FileHash)) sm.FileHash = null;
                sm.IsDlc = modName.StartsWith("pdlc_", StringComparison.OrdinalIgnoreCase);
                sm.IsMap = info.MapModName != null && string.Equals(modName, info.MapModName, StringComparison.OrdinalIgnoreCase);
                info.Mods.Add(sm);
            }
        }

        if (info.MapModName != null && !seen.Contains(info.MapModName))
        {
            SavegameMod mapMod = new SavegameMod();
            mapMod.ModName = info.MapModName;
            mapMod.Title = !string.IsNullOrEmpty(info.MapTitle) ? info.MapTitle : info.MapModName;
            mapMod.Required = true;
            mapMod.IsMap = true;
            mapMod.IsDlc = info.MapModName.StartsWith("pdlc_", StringComparison.OrdinalIgnoreCase);
            info.Mods.Add(mapMod);
        }

        int fileCount = 0;
        long totalBytes = 0;
        foreach (string f in Directory.EnumerateFiles(norm, "*", SearchOption.TopDirectoryOnly))
        {
            fileCount++;
            try { totalBytes += new FileInfo(f).Length; }
            catch (Exception) { }
        }
        info.FileCount = fileCount;
        info.TotalBytes = totalBytes;
        try { info.SubfolderCount = Directory.GetDirectories(norm, "*", SearchOption.TopDirectoryOnly).Length; }
        catch (Exception) { info.SubfolderCount = 0; }

        return info;
    }

    public static void CreateUploadZip(string saveDir, string destZip, Func<bool> cancelled)
    {
        string norm = AppEnv.NormalizeDir(saveDir);
        if (string.IsNullOrEmpty(norm) || !File.Exists(System.IO.Path.Combine(norm, "careerSavegame.xml")))
            throw new AppError("savegameInvalid", saveDir);

        string parent = System.IO.Path.GetDirectoryName(destZip);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        if (File.Exists(destZip)) File.Delete(destZip);

        try
        {
            using (ZipArchive zip = ZipFile.Open(destZip, ZipArchiveMode.Create))
            {
                foreach (string f in Directory.EnumerateFiles(norm, "*", SearchOption.TopDirectoryOnly))
                {
                    if (cancelled != null && cancelled()) throw new AppError("cancelled", null);
                    string entryName = System.IO.Path.GetFileName(f);
                    ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                    using (Stream input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (Stream output = entry.Open())
                    {
                        input.CopyTo(output);
                    }
                }
            }
        }
        catch (Exception)
        {
            try { if (File.Exists(destZip)) File.Delete(destZip); } catch (Exception) { }
            throw;
        }
    }

    private static string NodeText(XmlDocument doc, string xpath)
    {
        XmlNode n = doc.SelectSingleNode(xpath);
        if (n == null || n.InnerText == null) return null;
        string s = n.InnerText.Trim();
        return s.Length == 0 ? null : s;
    }

    private static string AttrText(XmlNode node, string name)
    {
        if (node.Attributes == null) return null;
        XmlAttribute a = node.Attributes[name];
        if (a == null || a.Value == null) return null;
        string s = a.Value.Trim();
        return s.Length == 0 ? null : s;
    }
}
