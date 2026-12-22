using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

internal sealed class PushRow
{
    public string ModName;
    public string FileName;
    public string Title;
    public string SaveVersion;
    public string LocalVersion;
    public string ServerVersion;
    public long LocalBytes = -1;
    public long ServerBytes = -1;
    public string LocalPath;
    public string LocalHash;
    public string SaveHash;
    public string Status;
    public string IconPath;
    public bool IsMap;
    public bool IsDlc;
    public bool Required;
    public bool ServerActive;
    public int ServerIndex = -1;
}

internal sealed class PushPlan
{
    public string ServerId;
    public string BaseUrl;
    public SavegameInfo Savegame;
    public int TargetSlot;
    public int ServerActiveSlot;
    public bool ServerOnline;
    public bool CanManageMods;
    public bool CanManageSavegames;
    public bool CanControlServer;
    public List<ServerSlotInfo> ServerSlots = new List<ServerSlotInfo>();
    public List<PushRow> Rows = new List<PushRow>();
    public long UploadBytes;
    public DateTime Created;
}

internal static partial class Sync
{
    private sealed class LocalCandidate
    {
        public string Path;
        public long Length;
        public int Priority;
    }

    private static Dictionary<string, List<LocalCandidate>> IndexAllLocalMods(Config cfg)
    {
        Dictionary<string, List<LocalCandidate>> index = new Dictionary<string, List<LocalCandidate>>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Action<string, int, bool> scanDir = (dir, priority, recurseDirect) =>
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            List<string> roots = new List<string>();
            roots.Add(dir);
            if (recurseDirect)
            {
                try
                {
                    foreach (string sub in Directory.GetDirectories(dir))
                    {
                        if (NativeLinks.IsReparsePoint(sub)) continue;
                        roots.Add(sub);
                    }
                }
                catch (Exception) { }
            }
            foreach (string root in roots)
            {
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(root, "*.zip", SearchOption.TopDirectoryOnly).ToList(); }
                catch (Exception) { continue; }
                foreach (string f in files)
                {
                    string norm;
                    try { norm = AppEnv.NormalizeDir(f); }
                    catch (Exception) { continue; }
                    if (!seenPaths.Add(norm)) continue;
                    string modName = Path.GetFileNameWithoutExtension(f);
                    List<LocalCandidate> list;
                    if (!index.TryGetValue(modName, out list))
                    {
                        list = new List<LocalCandidate>();
                        index[modName] = list;
                    }
                    LocalCandidate lc = new LocalCandidate();
                    lc.Path = norm;
                    lc.Priority = priority;
                    try { lc.Length = new FileInfo(norm).Length; }
                    catch (Exception) { lc.Length = -1; }
                    list.Add(lc);
                }
            }
        };

        scanDir(AppEnv.ActiveModsDirectoryOverride(), 0, false);
        scanDir(Path.Combine(AppEnv.GameDocumentsDir, "mods"), 1, false);
        if (!string.IsNullOrEmpty(cfg.Library))
        {
            scanDir(cfg.Library, 2, true);
            scanDir(StoreDir(cfg.Library), 3, false);
        }
        foreach (ServerEntry s in cfg.Servers)
        {
            if (!string.IsNullOrEmpty(s.Target)) scanDir(s.Target, 3, false);
        }
        return index;
    }

    private static LocalCandidate ResolveLocalMod(Config cfg, SavegameMod sm, List<LocalCandidate> cands, Job job, out string matchedHash)
    {
        matchedHash = null;
        if (cands == null || cands.Count == 0) return null;
        List<LocalCandidate> ordered = cands.OrderBy(c => c.Priority).ToList();

        if (!string.IsNullOrEmpty(sm.FileHash))
        {
            foreach (LocalCandidate c in ordered)
            {
                if (c.Length < 0) continue;
                try
                {
                    string h = GameHash(cfg, c.Path, sm.ModName, job);
                    if (string.Equals(h, sm.FileHash, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedHash = h;
                        return c;
                    }
                }
                catch (AppError ae)
                {
                    if (ae.Code == "cancelled") throw;
                }
                catch (Exception) { }
            }
            return null;
        }

        if (!string.IsNullOrEmpty(sm.Version))
        {
            foreach (LocalCandidate c in ordered)
            {
                ZipInfo zi = ReadZip(c.Path);
                if (VersionEq(zi.Version, sm.Version)) return c;
            }
            return null;
        }

        return ordered.Count == 1 ? ordered[0] : null;
    }

    public static PushPlan CheckPush(Config cfg, ServerEntry server, string savegameDir, int targetSlot, Job job)
    {
        string baseUrl = ServerPage.BaseUrl(server.Url);
        if (!ServerPage.HasLogin(baseUrl)) throw new AppError("adminLoginRequired", null);

        job.Step("scan", 1);
        SavegameInfo sg = Savegame.Read(savegameDir);
        Dictionary<string, List<LocalCandidate>> localIndex = IndexAllLocalMods(cfg);
        job.ThrowIfCancelled();

        job.Step("fetch", 1);
        ServerAdminStatus adminStatus = ServerAdmin.FetchStatus(baseUrl);
        bool canManage;
        List<ServerMod> serverDlcs;
        List<ServerMod> serverMods = ServerPage.FetchAllowEmpty(baseUrl, out canManage, out serverDlcs);
        job.ThrowIfCancelled();

        Dictionary<string, ServerMod> srvModByName = new Dictionary<string, ServerMod>(StringComparer.OrdinalIgnoreCase);
        foreach (ServerMod m in serverMods) if (!srvModByName.ContainsKey(m.ModName)) srvModByName[m.ModName] = m;

        Dictionary<string, ServerMod> srvDlcByName = new Dictionary<string, ServerMod>(StringComparer.OrdinalIgnoreCase);
        foreach (ServerMod d in serverDlcs)
        {
            string normKey = ServerPage.NormalizeDlcName(d.ModName);
            if (normKey.Length > 0 && !srvDlcByName.ContainsKey(normKey)) srvDlcByName[normKey] = d;
        }

        List<ServerMod> toProbe = new List<ServerMod>();
        foreach (SavegameMod sm in sg.Mods)
        {
            if (sm.IsDlc) continue;
            ServerMod srv;
            if (srvModByName.TryGetValue(sm.ModName, out srv) && srv.Url != null) toProbe.Add(srv);
        }

        job.Step("probe", toProbe.Count);
        ParallelOptions po = new ParallelOptions();
        po.MaxDegreeOfParallelism = 8;
        Parallel.ForEach(toProbe, po, m =>
        {
            if (job.Cancel) return;
            try { m.Bytes = ServerPage.ProbeSize(m.Url); }
            catch (Exception) { }
            Interlocked.Increment(ref job.Done);
        });
        job.ThrowIfCancelled();

        HashSet<string> sgModNames = new HashSet<string>(sg.Mods.Select(x => x.ModName), StringComparer.OrdinalIgnoreCase);
        int extraCount = serverMods.Count(m => !sgModNames.Contains(m.ModName));
        job.Step("compare", sg.Mods.Count + extraCount);

        PushPlan plan = new PushPlan();
        plan.ServerId = server.Id;
        plan.BaseUrl = baseUrl;
        plan.Savegame = sg;
        plan.ServerActiveSlot = adminStatus.ActiveSlot;
        plan.ServerOnline = adminStatus.IsOnline;
        plan.CanManageMods = adminStatus.CanManageMods || canManage;
        plan.CanManageSavegames = adminStatus.CanManageSavegames;
        plan.CanControlServer = adminStatus.CanControlServer;
        plan.ServerSlots = adminStatus.Slots;
        plan.Created = DateTime.Now;

        if (targetSlot >= 1 && targetSlot <= 20) plan.TargetSlot = targetSlot;
        else if (sg.SlotNumber >= 1 && sg.SlotNumber <= 20) plan.TargetSlot = sg.SlotNumber;
        else if (adminStatus.ActiveSlot >= 1 && adminStatus.ActiveSlot <= 20) plan.TargetSlot = adminStatus.ActiveSlot;
        else plan.TargetSlot = 1;

        foreach (SavegameMod sm in sg.Mods)
        {
            job.ThrowIfCancelled();
            job.Current = sm.Title;
            PushRow row = new PushRow();
            row.ModName = sm.ModName;
            row.FileName = sm.ModName + (sm.IsDlc ? ".dlc" : ".zip");
            row.Title = sm.Title;
            row.SaveVersion = sm.Version;
            row.SaveHash = sm.FileHash;
            row.IsMap = sm.IsMap;
            row.IsDlc = sm.IsDlc;
            row.Required = sm.Required;

            if (sm.IsDlc)
            {
                ServerMod dlc = null;
                string normKey = ServerPage.NormalizeDlcName(sm.ModName);
                bool foundDlc = normKey.Length > 0 && srvDlcByName.TryGetValue(normKey, out dlc);
                if (!foundDlc) dlc = null;
                if (!foundDlc && !string.IsNullOrEmpty(sm.Title))
                {
                    foreach (ServerMod cand in serverDlcs)
                    {
                        if (!string.IsNullOrEmpty(cand.Title) && SameName(cand.Title, sm.Title))
                        {
                            dlc = cand;
                            foundDlc = true;
                            break;
                        }
                    }
                }
                if (foundDlc && dlc != null)
                {
                    row.Title = dlc.Title ?? row.Title;
                    row.ServerVersion = dlc.Version;
                    row.ServerActive = dlc.Active;
                    row.Status = "dlc_ok";
                }
                else
                {
                    row.Status = "dlc_missing";
                }
                plan.Rows.Add(row);
                job.Done++;
                continue;
            }

            List<LocalCandidate> cands;
            localIndex.TryGetValue(sm.ModName, out cands);
            string localHash;
            LocalCandidate best = ResolveLocalMod(cfg, sm, cands, job, out localHash);
            bool mpSupported = true;
            if (best != null)
            {
                row.LocalPath = best.Path;
                row.LocalBytes = best.Length;
                row.FileName = Path.GetFileName(best.Path);
                row.IconPath = best.Path;
                ZipInfo zi = ReadZip(best.Path);
                row.LocalVersion = zi.Version;
                if (zi.IsMap) row.IsMap = true;
                mpSupported = zi.MultiplayerSupported;
                if (localHash == null) localHash = GameHash(cfg, best.Path, sm.ModName, job);
                row.LocalHash = localHash;
            }

            ServerMod srv;
            bool onServer = srvModByName.TryGetValue(sm.ModName, out srv);
            if (onServer)
            {
                row.ServerVersion = srv.Version;
                row.ServerBytes = srv.Bytes >= 0 ? srv.Bytes : ServerPage.ParseSize(srv.SizeText);
                row.ServerActive = srv.Active;
                row.ServerIndex = srv.Index;
                if (!string.IsNullOrEmpty(srv.Title)) row.Title = srv.Title;
            }

            if (best == null)
            {
                if (cands != null && cands.Count > 0)
                {
                    LocalCandidate fallbackCand = cands.OrderBy(c => c.Priority).First();
                    row.IconPath = fallbackCand.Path;
                    row.LocalBytes = fallbackCand.Length;
                    try
                    {
                        ZipInfo zi = ReadZip(fallbackCand.Path);
                        row.LocalVersion = zi.Version;
                        if (zi.IsMap) row.IsMap = true;
                    }
                    catch (Exception) { }
                    row.Status = "mismatch";
                }
                else
                {
                    row.Status = "missing";
                }
            }
            else if (!mpSupported)
            {
                row.Status = "no_mp";
            }
            else if (!onServer)
            {
                row.Status = "upload";
            }
            else
            {
                string serverHash = null;
                if (srv.Bytes >= 0)
                {
                    string sk = ServerKey(baseUrl, srv.FileName, srv.Bytes, srv.Version);
                    lock (Config.Sync) cfg.ServerHashes.TryGetValue(sk, out serverHash);
                }

                bool matches;
                if (serverHash != null && row.LocalHash != null)
                    matches = string.Equals(serverHash, row.LocalHash, StringComparison.OrdinalIgnoreCase);
                else if (srv.Bytes >= 0 && row.LocalBytes >= 0)
                    matches = srv.Bytes == row.LocalBytes && VersionEq(row.LocalVersion, srv.Version);
                else
                    matches = VersionEq(row.LocalVersion, srv.Version);

                if (!matches) row.Status = "replace";
                else if (!srv.Active) row.Status = "activate";
                else row.Status = "ok";
            }

            plan.Rows.Add(row);
            job.Done++;
        }

        foreach (ServerMod srv in serverMods)
        {
            if (sgModNames.Contains(srv.ModName)) continue;
            job.ThrowIfCancelled();
            job.Current = srv.Title;

            PushRow row = new PushRow();
            row.ModName = srv.ModName;
            row.FileName = srv.FileName;
            row.Title = srv.Title;
            row.ServerVersion = srv.Version;
            row.ServerBytes = srv.Bytes >= 0 ? srv.Bytes : ServerPage.ParseSize(srv.SizeText);
            row.ServerActive = srv.Active;
            row.ServerIndex = srv.Index;
            row.IsMap = srv.IsMap;
            row.Status = srv.Active ? "deactivate" : "unused";

            List<LocalCandidate> cands;
            if (localIndex.TryGetValue(srv.ModName, out cands) && cands.Count > 0)
                row.IconPath = cands.OrderBy(c => c.Priority).First().Path;

            plan.Rows.Add(row);
            job.Done++;
        }

        plan.UploadBytes = plan.Rows.Where(r => r.Status == "upload" || r.Status == "replace").Sum(r => Math.Max(0, r.LocalBytes));
        AppEnv.Log("PushGeprueft", server.Name + ": " + PushSummary(plan));
        return plan;
    }

    public static void ApplyPush(Config cfg, ServerEntry server, PushPlan plan, bool uploadSavegame, int targetSlot, bool stopIfRunning, bool startAfter, Job job)
    {
        string baseUrl = ServerPage.BaseUrl(server.Url);
        if (!ServerPage.HasLogin(baseUrl)) throw new AppError("adminLoginRequired", null);

        if (targetSlot < 1 || targetSlot > 20) targetSlot = plan.TargetSlot;
        if (targetSlot < 1 || targetSlot > 20) targetSlot = 1;

        PushBackupInfo pendingBackup = PushBackup.PendingFailedForServer(server.Id);
        if (pendingBackup != null)
            throw new AppError("pendingRestoreRequired", pendingBackup.Id);

        List<PushRow> missingRows = plan.Rows.Where(r => r.Status == "missing").ToList();
        if (missingRows.Count > 0) throw new AppError("missingLocalMods", missingRows.Count.ToString(CultureInfo.InvariantCulture));

        List<PushRow> mismatchRows = plan.Rows.Where(r => r.Status == "mismatch").ToList();
        if (mismatchRows.Count > 0)
        {
            string names = string.Join(", ", mismatchRows.Select(r => r.ModName).ToArray());
            throw new AppError("exactModMismatch", names);
        }

        List<PushRow> uploadRows = plan.Rows.Where(r => r.Status == "upload").ToList();
        List<PushRow> replaceRows = plan.Rows.Where(r => r.Status == "replace").ToList();
        List<PushRow> toUpload = uploadRows.Concat(replaceRows).ToList();

        if (!plan.CanManageMods && toUpload.Count > 0)
            throw new AppError("noModRights", null);
        if (uploadSavegame && !plan.CanManageSavegames)
            throw new AppError("noSavegameRights", null);

        ServerAdminStatus liveStatus = ServerAdmin.FetchStatus(baseUrl);
        bool needSlotChange = uploadSavegame || targetSlot != liveStatus.ActiveSlot;
        if (liveStatus.IsOnline && !stopIfRunning) throw new AppError("serverRunningPush", null);
        if (!liveStatus.CanControlServer && (liveStatus.IsOnline || startAfter || needSlotChange))
            throw new AppError("noControlRights", null);

        // Pre-stop check: verify live server mods haven't changed and all replaced mods are downloadable
        bool liveCanManage;
        List<ServerMod> liveDlcs;
        List<ServerMod> liveMods = ServerPage.FetchAllowEmpty(baseUrl, out liveCanManage, out liveDlcs);
        Dictionary<string, ServerMod> liveModByName = new Dictionary<string, ServerMod>(StringComparer.OrdinalIgnoreCase);
        foreach (ServerMod m in liveMods) if (!liveModByName.ContainsKey(m.ModName)) liveModByName[m.ModName] = m;

        foreach (PushRow r in uploadRows)
        {
            if (liveModByName.ContainsKey(r.ModName))
                throw new AppError("serverChangedSinceCheck", r.ModName);
        }

        ServerSlotInfo targetSlotInfo = null;
        if (liveStatus.Slots != null)
        {
            foreach (ServerSlotInfo sl in liveStatus.Slots)
            {
                if (sl.Slot == targetSlot) { targetSlotInfo = sl; break; }
            }
        }
        if (uploadSavegame && (targetSlotInfo == null || !targetSlotInfo.Known))
            throw new AppError("slotStateUnknown", targetSlot.ToString(CultureInfo.InvariantCulture));
        bool preSlotOccupied = uploadSavegame && targetSlotInfo.Occupied;

        // Phase 1 (while server is still online): back up & CRC/SHA-256 verify all replaced mods
        // If mod backup fails, the server is never stopped at all.
        int backupCount = replaceRows.Count + (preSlotOccupied ? 1 : 0);
        job.Step("backup", Math.Max(1, backupCount));
        job.BytesDone = 0;
        job.BytesTotal = replaceRows.Sum(r => Math.Max(0, r.ServerBytes));

        string backupDir = PushBackup.CreateDir(server.Id);
        PushBackupInfo backup = new PushBackupInfo();
        backup.Id = Path.GetFileName(backupDir);
        backup.ServerId = server.Id;
        backup.ServerName = server.Name;
        backup.BaseUrl = baseUrl;
        backup.Created = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        backup.Dir = backupDir;
        backup.TargetSlot = targetSlot;
        backup.SlotWasOccupied = preSlotOccupied;
        backup.WasOnline = liveStatus.IsOnline;
        backup.PreviousActiveSlot = liveStatus.ActiveSlot;
        foreach (ServerMod m in liveMods) if (m.Active && !string.IsNullOrEmpty(m.ModName)) backup.PreviousActiveMods.Add(m.ModName);
        foreach (ServerMod d in liveDlcs) if (d.Active && !string.IsNullOrEmpty(d.ModName)) backup.PreviousActiveDlcs.Add(d.ModName);

        foreach (PushRow r in replaceRows)
        {
            job.ThrowIfCancelled();
            job.Current = r.Title;
            ServerMod liveMod;
            if (!liveModByName.TryGetValue(r.ModName, out liveMod) || string.IsNullOrEmpty(liveMod.Url))
                throw new AppError("backupNoDownload", r.FileName);
            string destFile = Path.Combine(backupDir, Path.Combine("mods", r.FileName));
            ServerAdmin.DownloadAuthFile(baseUrl, liveMod.Url, destFile, "backupNoDownload", r.FileName, n => Interlocked.Add(ref job.BytesDone, n), () => job.Cancel);
            string sha;
            PushBackup.VerifyZip(destFile, "modDesc.xml", out sha);
            BackupModEntry entry = new BackupModEntry();
            entry.ModName = r.ModName;
            entry.FileName = r.FileName;
            entry.ServerVersion = liveMod.Version;
            entry.BackupFile = destFile;
            entry.Sha256 = sha;
            entry.Bytes = SizeOf(destFile);
            backup.ReplacedMods.Add(entry);
            job.Done++;
        }

        backup.Mutated = false;
        PushBackup.Save(backup);

        // Phase 2: Stop server if online, then re-verify mods & back up target savegame AFTER stop
        bool stoppedByUs = false;
        try
        {
            job.Step("stop", 1);
            if (liveStatus.IsOnline)
            {
                job.ThrowIfCancelled();
                job.Current = server.Name;
                stoppedByUs = true;
                ServerAdmin.StopServer(baseUrl, job);
            }
            job.Done = 1;

            bool postCanManage;
            List<ServerMod> postDlcs;
            List<ServerMod> postMods = ServerPage.FetchAllowEmpty(baseUrl, out postCanManage, out postDlcs);
            HashSet<string> postModNames = new HashSet<string>(postMods.Select(m => m.ModName), StringComparer.OrdinalIgnoreCase);
            foreach (PushRow r in uploadRows)
            {
                if (postModNames.Contains(r.ModName))
                    throw new AppError("serverChangedSinceCheck", r.ModName);
            }

            if (uploadSavegame)
            {
                ServerAdminStatus postStatus = ServerAdmin.FetchStatus(baseUrl);
                ServerSlotInfo postSlotInfo = null;
                if (postStatus.Slots != null)
                {
                    foreach (ServerSlotInfo sl in postStatus.Slots)
                    {
                        if (sl.Slot == targetSlot) { postSlotInfo = sl; break; }
                    }
                }
                if (postSlotInfo == null || !postSlotInfo.Known)
                    throw new AppError("slotStateUnknown", targetSlot.ToString(CultureInfo.InvariantCulture));
                if (!postSlotInfo.Occupied && !ServerAdmin.ConfirmSavegameSlotEmpty(baseUrl, targetSlot))
                    throw new AppError("slotStateUnknown", targetSlot.ToString(CultureInfo.InvariantCulture));
                backup.SlotWasOccupied = postSlotInfo.Occupied;
                if (postSlotInfo.Occupied)
                {
                    job.Step("backup", 1);
                    job.BytesDone = 0;
                    job.BytesTotal = 0;
                    job.ThrowIfCancelled();
                    job.Current = "Savegame " + targetSlot.ToString(CultureInfo.InvariantCulture);
                    string sgDest = Path.Combine(backupDir, "savegame" + targetSlot.ToString(CultureInfo.InvariantCulture) + ".zip");
                    ServerAdmin.DownloadSavegameBackup(baseUrl, targetSlot, postSlotInfo.DownloadUrl, sgDest, n => Interlocked.Add(ref job.BytesDone, n), () => job.Cancel);
                    string sha;
                    PushBackup.VerifyZip(sgDest, "careerSavegame.xml", out sha);
                    backup.SavegameBackupFile = sgDest;
                    backup.SavegameSha256 = sha;
                    backup.SavegameBytes = SizeOf(sgDest);
                    job.Done = 1;
                }
            }
            if (backupCount == 0) job.Done = 1;
            backup.Mutated = false;
            PushBackup.Save(backup);
            AppEnv.Log("PushBackup", server.Name + " -> " + backup.Id + " (mods=" + backup.ReplacedMods.Count.ToString(CultureInfo.InvariantCulture) + ", savegame=" + backup.SlotWasOccupied.ToString() + ")");
        }
        catch (Exception ex)
        {
            // Post-stop backup, cancel during stop, or pre-mutation check failed: restart server if we stopped it; nothing was mutated.
            if (stoppedByUs)
            {
                bool backOnline = false;
                try
                {
                    AppEnv.Log("PushBackup", server.Name + ": waiting for offline and restarting server after aborted/failed stop/backup");
                    ServerAdmin.WaitUntilOffline(baseUrl, 45);
                    ServerAdmin.StartServer(baseUrl, null);
                    backOnline = ServerAdmin.FetchStatus(baseUrl).IsOnline;
                }
                catch (Exception restartEx)
                {
                    AppEnv.Log("PushBackup", server.Name + ": restart after failed stop/backup failed: " + restartEx.Message);
                }
                if (!backOnline)
                {
                    backup.Mutated = true;
                    backup.FailedStep = job.Phase;
                    backup.FailureMessage = ex.Message;
                    try { PushBackup.Save(backup); } catch (Exception) { }
                }
            }
            throw;
        }

        // From here on, server state may be mutated
        backup.Mutated = true;
        PushBackup.Save(backup);

        try
        {
            // Step 2: Deactivate replaced active mods, delete them (already backed up & verified), then upload new/replaced zips
            // Extra/unused mods are NEVER deleted from the server disk — only deactivated in SyncActiveMods.
            List<PushRow> deleteRows = new List<PushRow>(replaceRows);

            HashSet<string> activeToDeactivate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PushRow r in deleteRows)
            {
                if (r.ServerActive) activeToDeactivate.Add(r.ModName);
            }

            long uploadBytesTotal = toUpload.Sum(r => Math.Max(0, r.LocalBytes));
            job.Step("upload", Math.Max(1, toUpload.Count + (deleteRows.Count > 0 ? 1 : 0)));
            job.BytesDone = 0;
            job.BytesTotal = uploadBytesTotal;

            if (activeToDeactivate.Count > 0)
            {
                job.ThrowIfCancelled();
                job.Current = server.Name;
                ServerAdmin.DeactivateMods(baseUrl, activeToDeactivate, job);
            }

            if (deleteRows.Count > 0)
            {
                job.ThrowIfCancelled();
                bool dummyCanManage;
                List<ServerMod> dummyDlcs;
                List<ServerMod> currentMods = ServerPage.FetchAllowEmpty(baseUrl, out dummyCanManage, out dummyDlcs);
                HashSet<string> delNames = new HashSet<string>(deleteRows.Select(r => r.ModName), StringComparer.OrdinalIgnoreCase);
                foreach (string dn in delNames)
                {
                    if (!backup.DeletedMods.Contains(dn)) backup.DeletedMods.Add(dn);
                }
                PushBackup.Save(backup);
                ServerAdmin.DeleteMods(baseUrl, delNames, currentMods, job);
                job.Done++;
            }

            foreach (PushRow r in toUpload)
            {
                job.ThrowIfCancelled();
                job.Current = r.Title;
                ServerAdmin.UploadMod(baseUrl, r.LocalPath, n => Interlocked.Add(ref job.BytesDone, n), () => job.Cancel);
                if (r.Status == "upload" && !backup.UploadedNewMods.Contains(r.ModName))
                {
                    backup.UploadedNewMods.Add(r.ModName);
                    PushBackup.Save(backup);
                }
                if (!string.IsNullOrEmpty(r.LocalHash))
                {
                    string sk = ServerKey(baseUrl, r.FileName, r.LocalBytes, r.LocalVersion);
                    lock (Config.Sync) cfg.ServerHashes[sk] = r.LocalHash;
                }
                job.Done++;
            }
            cfg.Save();

            // Verify every uploaded mod actually landed on the server with expected version/size
            if (toUpload.Count > 0)
            {
                job.ThrowIfCancelled();
                bool verifyUpCanManage;
                List<ServerMod> verifyUpDlcs;
                List<ServerMod> verifyUpMods = ServerPage.FetchAllowEmpty(baseUrl, out verifyUpCanManage, out verifyUpDlcs);
                Dictionary<string, ServerMod> verifyUpMap = new Dictionary<string, ServerMod>(StringComparer.OrdinalIgnoreCase);
                foreach (ServerMod m in verifyUpMods) if (!verifyUpMap.ContainsKey(m.ModName)) verifyUpMap[m.ModName] = m;
                foreach (PushRow r in toUpload)
                {
                    ServerMod uploadedMod;
                    if (!verifyUpMap.TryGetValue(r.ModName, out uploadedMod))
                        throw new AppError("uploadVerifyFailed", r.FileName);
                    if (!string.IsNullOrEmpty(r.LocalVersion) && !string.IsNullOrEmpty(uploadedMod.Version) && !VersionEq(r.LocalVersion, uploadedMod.Version))
                        throw new AppError("uploadVerifyFailed", r.FileName + " (version mismatch)");
                    if (!string.IsNullOrEmpty(uploadedMod.Url) && r.LocalBytes >= 0)
                    {
                        long remoteBytes = ServerPage.ProbeSize(uploadedMod.Url);
                        if (remoteBytes >= 0 && remoteBytes != r.LocalBytes)
                            throw new AppError("uploadVerifyFailed", r.FileName + " (size mismatch)");
                    }
                }
            }

            // Step 3: Zip & upload savegame
            job.Step("savegame", 1);
            job.BytesDone = 0;
            job.BytesTotal = uploadSavegame ? Math.Max(0, plan.Savegame.TotalBytes) : 0;
            if (uploadSavegame)
            {
                job.ThrowIfCancelled();
                job.Current = plan.Savegame.Name;
                string tmpDir = TempDir;
                Directory.CreateDirectory(tmpDir);
                string zipPath = Path.Combine(tmpDir, "push_savegame_" + targetSlot.ToString(CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".zip");
                try
                {
                    Savegame.CreateUploadZip(plan.Savegame.Path, zipPath, () => job.Cancel);
                    long zipSize = SizeOf(zipPath);
                    if (zipSize > 0) job.BytesTotal = zipSize;
                    ServerAdmin.UploadSavegame(baseUrl, targetSlot, plan.Savegame.Name, zipPath, n => Interlocked.Add(ref job.BytesDone, n), () => job.Cancel);
                }
                finally
                {
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch (Exception) { }
                }

                // Verify the uploaded savegame slot is actually occupied on the server
                job.ThrowIfCancelled();
                ServerAdminStatus verifySgStatus = ServerAdmin.FetchStatus(baseUrl);
                ServerSlotInfo verifySgSlot = null;
                if (verifySgStatus.Slots != null)
                {
                    foreach (ServerSlotInfo sl in verifySgStatus.Slots)
                    {
                        if (sl.Slot == targetSlot) { verifySgSlot = sl; break; }
                    }
                }
                if (verifySgSlot == null || !verifySgSlot.Occupied)
                    throw new AppError("uploadVerifyFailed", "Savegame " + targetSlot.ToString(CultureInfo.InvariantCulture));
            }
            job.Done = 1;

            // Step 4: Select savegame slot & activate exact modset + DLCs
            job.Step("activate", 2);
            job.ThrowIfCancelled();
            if (needSlotChange)
            {
                job.Current = "Savegame " + targetSlot.ToString(CultureInfo.InvariantCulture);
                ServerAdmin.SelectSavegameSlot(baseUrl, targetSlot);
            }
            job.Done = 1;

            job.ThrowIfCancelled();
            HashSet<string> skippedNoMp = new HashSet<string>(plan.Rows.Where(r => r.Status == "no_mp").Select(r => r.ModName), StringComparer.OrdinalIgnoreCase);
            if (skippedNoMp.Count > 0) AppEnv.Log("PushSkipNoMp", string.Join(", ", skippedNoMp.ToArray()));
            HashSet<string> wantedMods = new HashSet<string>(plan.Savegame.Mods.Where(m => !m.IsDlc && !skippedNoMp.Contains(m.ModName)).Select(m => m.ModName), StringComparer.OrdinalIgnoreCase);
            HashSet<string> wantedDlcs = new HashSet<string>(plan.Savegame.Mods.Where(m => m.IsDlc).Select(m => m.ModName), StringComparer.OrdinalIgnoreCase);
            job.Current = server.Name;
            ServerAdmin.SyncActiveMods(baseUrl, wantedMods, wantedDlcs, job);
            job.Done = 2;

            // Pre-start safety gate: NEVER start the server if any required savegame mod or DLC is not active!
            if (startAfter)
            {
                job.ThrowIfCancelled();
                bool verifyCanManage;
                List<ServerMod> verifyDlcs;
                List<ServerMod> verifyMods = ServerPage.FetchAllowEmpty(baseUrl, out verifyCanManage, out verifyDlcs);

                HashSet<string> activeModNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ServerMod m in verifyMods) if (m.Active && !string.IsNullOrEmpty(m.ModName)) activeModNames.Add(m.ModName);

                HashSet<string> activeDlcNorms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ServerMod d in verifyDlcs)
                {
                    if (!d.Active) continue;
                    string dn = ServerPage.NormalizeDlcName(d.ModName);
                    if (dn.Length > 0) activeDlcNorms.Add(dn);
                }

                List<string> notActive = new List<string>();
                foreach (SavegameMod sm in plan.Savegame.Mods)
                {
                    if (sm.IsDlc)
                    {
                        string norm = ServerPage.NormalizeDlcName(sm.ModName);
                        if (norm.Length == 0 || !activeDlcNorms.Contains(norm))
                            notActive.Add(!string.IsNullOrEmpty(sm.Title) && sm.Title != sm.ModName ? sm.Title + " (" + sm.ModName + ")" : sm.ModName);
                    }
                    else
                    {
                        if (skippedNoMp.Contains(sm.ModName)) continue;
                        if (!activeModNames.Contains(sm.ModName))
                            notActive.Add(!string.IsNullOrEmpty(sm.Title) && sm.Title != sm.ModName ? sm.Title + " (" + sm.ModName + ")" : sm.ModName);
                    }
                }

                if (notActive.Count > 0)
                {
                    string missingList = string.Join(", ", notActive.ToArray());
                    AppEnv.Log("PushVerifyFailed", missingList);
                    throw new AppError("activationIncomplete", missingList);
                }
            }

            // Step 5: Restart server if requested
            job.Step("start", 1);
            if (startAfter)
            {
                job.ThrowIfCancelled();
                job.Current = server.Name;
                ServerAdmin.StartServer(baseUrl, job);
            }
            job.Done = 1;

            backup.Completed = true;
            backup.FailedStep = null;
            backup.FailureMessage = null;
            PushBackup.Save(backup);
            AppEnv.Log("Hochgeladen", server.Name + " Slot " + targetSlot.ToString(CultureInfo.InvariantCulture) + " (" + PushSummary(plan) + ")");
        }
        catch (Exception ex)
        {
            backup.FailedStep = job.Phase;
            backup.FailureMessage = ex.Message;
            try { PushBackup.Save(backup); } catch (Exception) { }
            throw;
        }
    }

    public static void RestorePush(Config cfg, ServerEntry server, PushBackupInfo backup, Job job)
    {
        if (backup == null) throw new AppError("backupMissing", "");
        string baseUrl = ServerPage.BaseUrl(server.Url);
        if (!ServerPage.HasLogin(baseUrl)) throw new AppError("adminLoginRequired", null);

        HashSet<string> deletedSet = new HashSet<string>(backup.DeletedMods ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        List<BackupModEntry> modsToRestore = new List<BackupModEntry>();
        foreach (BackupModEntry entry in backup.ReplacedMods)
        {
            if (deletedSet.Count == 0 || deletedSet.Contains(entry.ModName))
                modsToRestore.Add(entry);
        }

        // Pre-flight check BEFORE mutating/stopping/deleting anything on server:
        // verify every backup file exists, passes full ZIP CRC-32 check, and matches stored SHA-256.
        foreach (BackupModEntry entry in modsToRestore)
        {
            if (string.IsNullOrEmpty(entry.BackupFile) || !File.Exists(entry.BackupFile))
                throw new AppError("backupMissing", entry.FileName);
            string actualSha;
            PushBackup.VerifyZip(entry.BackupFile, "modDesc.xml", out actualSha);
            if (!string.IsNullOrEmpty(entry.Sha256) && !string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new AppError("backupCorrupt", entry.FileName);
        }
        bool restoreSavegame = backup.SlotWasOccupied && !string.IsNullOrEmpty(backup.SavegameBackupFile);
        if (restoreSavegame)
        {
            string sgName = Path.GetFileName(backup.SavegameBackupFile);
            if (!File.Exists(backup.SavegameBackupFile))
                throw new AppError("backupMissing", sgName);
            string actualSha;
            PushBackup.VerifyZip(backup.SavegameBackupFile, "careerSavegame.xml", out actualSha);
            if (!string.IsNullOrEmpty(backup.SavegameSha256) && !string.Equals(actualSha, backup.SavegameSha256, StringComparison.OrdinalIgnoreCase))
                throw new AppError("backupCorrupt", sgName);
        }

        ServerAdminStatus liveStatus = ServerAdmin.FetchStatus(baseUrl);

        // Step 1: Stop server if online
        job.Step("stop", 1);
        if (liveStatus.IsOnline)
        {
            job.ThrowIfCancelled();
            job.Current = server.Name;
            ServerAdmin.StopServer(baseUrl, job);
        }
        job.Done = 1;

        // Step 2: Re-upload backed up versions of replaced mods
        long uploadBytesTotal = modsToRestore.Sum(e => Math.Max(0, SizeOf(e.BackupFile)));
        job.Step("upload", Math.Max(1, modsToRestore.Count));
        job.BytesDone = 0;
        job.BytesTotal = uploadBytesTotal;
        if (modsToRestore.Count > 0)
        {
            bool dummyCanManage;
            List<ServerMod> dummyDlcs;
            List<ServerMod> currentMods = ServerPage.FetchAllowEmpty(baseUrl, out dummyCanManage, out dummyDlcs);
            HashSet<string> currentByName = new HashSet<string>(currentMods.Select(m => m.ModName), StringComparer.OrdinalIgnoreCase);
            HashSet<string> activeToDeactivate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> toDeleteFirst = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (BackupModEntry entry in modsToRestore)
            {
                if (!currentByName.Contains(entry.ModName)) continue;
                toDeleteFirst.Add(entry.ModName);
                ServerMod cur = currentMods.FirstOrDefault(m => string.Equals(m.ModName, entry.ModName, StringComparison.OrdinalIgnoreCase));
                if (cur != null && cur.Active) activeToDeactivate.Add(entry.ModName);
            }
            if (activeToDeactivate.Count > 0)
            {
                job.ThrowIfCancelled();
                ServerAdmin.DeactivateMods(baseUrl, activeToDeactivate, job);
            }
            if (toDeleteFirst.Count > 0)
            {
                job.ThrowIfCancelled();
                currentMods = ServerPage.FetchAllowEmpty(baseUrl, out dummyCanManage, out dummyDlcs);
                ServerAdmin.DeleteMods(baseUrl, toDeleteFirst, currentMods, job);
            }
            foreach (BackupModEntry entry in modsToRestore)
            {
                job.ThrowIfCancelled();
                job.Current = entry.FileName;
                ServerAdmin.UploadMod(baseUrl, entry.BackupFile, n => Interlocked.Add(ref job.BytesDone, n), () => job.Cancel);
                job.Done++;
            }

            // Verify every restored mod landed on the server with expected version/size
            job.ThrowIfCancelled();
            bool verifyModCanManage;
            List<ServerMod> verifyModDlcs;
            List<ServerMod> verifyModList = ServerPage.FetchAllowEmpty(baseUrl, out verifyModCanManage, out verifyModDlcs);
            Dictionary<string, ServerMod> verifyModMap = new Dictionary<string, ServerMod>(StringComparer.OrdinalIgnoreCase);
            foreach (ServerMod m in verifyModList) if (!verifyModMap.ContainsKey(m.ModName)) verifyModMap[m.ModName] = m;
            foreach (BackupModEntry entry in modsToRestore)
            {
                ServerMod restoredMod;
                if (!verifyModMap.TryGetValue(entry.ModName, out restoredMod))
                    throw new AppError("uploadVerifyFailed", entry.FileName);
                if (!string.IsNullOrEmpty(entry.ServerVersion) && !string.IsNullOrEmpty(restoredMod.Version) && !VersionEq(entry.ServerVersion, restoredMod.Version))
                    throw new AppError("uploadVerifyFailed", entry.FileName + " (version mismatch)");
                long localBkSize = SizeOf(entry.BackupFile);
                if (!string.IsNullOrEmpty(restoredMod.Url) && localBkSize >= 0)
                {
                    long remoteBytes = ServerPage.ProbeSize(restoredMod.Url);
                    if (remoteBytes >= 0 && remoteBytes != localBkSize)
                        throw new AppError("uploadVerifyFailed", entry.FileName + " (size mismatch)");
                }
            }
        }
        else
        {
            job.Done = 1;
        }

        // Step 3: Restore previous savegame slot backup
        job.Step("savegame", 1);
        job.BytesDone = 0;
        job.BytesTotal = restoreSavegame ? Math.Max(0, SizeOf(backup.SavegameBackupFile)) : 0;
        if (restoreSavegame)
        {
            job.ThrowIfCancelled();
            job.Current = "Savegame " + backup.TargetSlot.ToString(CultureInfo.InvariantCulture);
            ServerAdmin.UploadSavegame(baseUrl, backup.TargetSlot, "", backup.SavegameBackupFile, n => Interlocked.Add(ref job.BytesDone, n), () => job.Cancel);

            // Verify the restored savegame slot is actually occupied on the server
            job.ThrowIfCancelled();
            ServerAdminStatus verifySgStatus = ServerAdmin.FetchStatus(baseUrl);
            ServerSlotInfo verifySgSlot = null;
            if (verifySgStatus.Slots != null)
            {
                foreach (ServerSlotInfo sl in verifySgStatus.Slots)
                {
                    if (sl.Slot == backup.TargetSlot) { verifySgSlot = sl; break; }
                }
            }
            if (verifySgSlot == null || !verifySgSlot.Occupied)
                throw new AppError("uploadVerifyFailed", "Savegame " + backup.TargetSlot.ToString(CultureInfo.InvariantCulture));
        }
        job.Done = 1;

        // Step 4: Restore previous active slot and active mods/DLCs
        job.Step("activate", 2);
        if (backup.PreviousActiveSlot >= 1 && backup.PreviousActiveSlot <= 20)
        {
            job.ThrowIfCancelled();
            job.Current = "Savegame " + backup.PreviousActiveSlot.ToString(CultureInfo.InvariantCulture);
            ServerAdmin.SelectSavegameSlot(baseUrl, backup.PreviousActiveSlot);
        }
        job.Done = 1;

        job.ThrowIfCancelled();
        job.Current = server.Name;
        HashSet<string> prevMods = new HashSet<string>(backup.PreviousActiveMods ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        HashSet<string> prevDlcs = new HashSet<string>(backup.PreviousActiveDlcs ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        ServerAdmin.SyncActiveMods(baseUrl, prevMods, prevDlcs, job);
        job.Done = 2;

        // Verify previous active mods and DLCs are actually active BEFORE starting the server
        job.ThrowIfCancelled();
        bool verifyCanManage;
        List<ServerMod> verifyDlcs;
        List<ServerMod> verifyMods = ServerPage.FetchAllowEmpty(baseUrl, out verifyCanManage, out verifyDlcs);

        HashSet<string> activeModNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ServerMod m in verifyMods) if (m.Active && !string.IsNullOrEmpty(m.ModName)) activeModNames.Add(m.ModName);

        HashSet<string> activeDlcNorms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ServerMod d in verifyDlcs)
        {
            if (!d.Active) continue;
            string dn = ServerPage.NormalizeDlcName(d.ModName);
            if (dn.Length > 0) activeDlcNorms.Add(dn);
        }

        List<string> notActive = new List<string>();
        foreach (string modName in prevMods)
        {
            if (!string.IsNullOrEmpty(modName) && !activeModNames.Contains(modName))
                notActive.Add(modName);
        }
        foreach (string dlcName in prevDlcs)
        {
            if (string.IsNullOrEmpty(dlcName)) continue;
            string norm = ServerPage.NormalizeDlcName(dlcName);
            if (norm.Length == 0 || !activeDlcNorms.Contains(norm))
                notActive.Add(dlcName);
        }
        if (notActive.Count > 0)
        {
            string missingList = string.Join(", ", notActive.ToArray());
            AppEnv.Log("PushRestoreVerifyFailed", missingList);
            throw new AppError("activationIncomplete", missingList);
        }

        // Step 5: Restart server if it was online before the push
        job.Step("start", 1);
        if (backup.WasOnline)
        {
            job.ThrowIfCancelled();
            job.Current = server.Name;
            ServerAdmin.StartServer(baseUrl, job);
        }
        job.Done = 1;

        backup.Restored = true;
        backup.Completed = true;
        backup.FailedStep = null;
        backup.FailureMessage = null;
        PushBackup.Save(backup);
        AppEnv.Log("PushRestore", server.Name + " <- " + backup.Id);
    }

    public static string PushSummary(PushPlan plan)
    {
        return string.Join(", ", plan.Rows.GroupBy(r => r.Status).Select(g => g.Key + "=" + g.Count().ToString(CultureInfo.InvariantCulture)).ToArray());
    }
}
