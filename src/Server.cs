using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

internal sealed class SyncServer
{
    private readonly string token = Guid.NewGuid().ToString("N");
    private readonly string uiLang = AppEnv.UiLanguage();
    private readonly Dictionary<string, Plan> plans = new Dictionary<string, Plan>();
    private readonly Dictionary<string, PushPlan> pushPlans = new Dictionary<string, PushPlan>();
    private readonly Dictionary<string, string> stamps = new Dictionary<string, string>();
    private Config cfg;
    private Job job;
    private byte[] html;
    private DateTime lastPing = DateTime.Now;
    private bool firstPingSeen;
    private DateTime byeAt = DateTime.MinValue;
    private bool running = true;
    private Process window;
    private DateTime windowStart;
    private bool restart;

    public void Run(int port, bool noBrowser, string urlFile)
    {
        cfg = Config.Load();
        html = ReadResource("index.html");
        Updater.CleanUp();
        Updater.CheckInBackground();
        if (port == 0) port = FreePort();
        string prefix = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/";
        HttpListener listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        string url = prefix + "?t=" + token;
        AppEnv.Log("ServerSync", "Gestartet auf " + prefix);
        try { File.WriteAllText(InstanceFile, url, new UTF8Encoding(false)); } catch (Exception) { }

        if (!noBrowser) OpenWindow(url);
        else if (!string.IsNullOrEmpty(urlFile)) File.WriteAllText(urlFile, url, new UTF8Encoding(false));

        while (running)
        {
            Task<HttpListenerContext> task = listener.GetContextAsync();
            while (!task.Wait(1000))
            {
                bool busy = job != null && !job.Finished && !(job.Cancel && (job.Kind == "check" || job.Kind == "verify" || job.Kind == "pushcheck"));
                if (busy) continue;
                if (window != null && window.HasExited)
                {
                    bool handedOff = DateTime.Now.Subtract(windowStart).TotalSeconds < 15;
                    window = null;
                    if (!handedOff) { running = false; break; }
                }
                double idle = DateTime.Now.Subtract(lastPing).TotalSeconds;
                bool closed = byeAt > DateTime.MinValue && lastPing <= byeAt && DateTime.Now.Subtract(byeAt).TotalSeconds > 5;
                if (closed || (firstPingSeen && idle > 600) || (!firstPingSeen && idle > 120)) { running = false; break; }
            }
            if (!running) break;
            Handle(task.Result);
        }
        if (job != null && !job.Finished) job.Cancel = true;
        listener.Stop();
        listener.Close();
        try { cfg.Save(); } catch (Exception) { }
        try { if (File.Exists(InstanceFile) && File.ReadAllText(InstanceFile).Trim() == url) File.Delete(InstanceFile); } catch (Exception) { }
        AppEnv.Log("ServerSync", "Beendet");
        if (restart) Process.Start(Assembly.GetExecutingAssembly().Location, noBrowser ? "-NoBrowser" + (string.IsNullOrEmpty(urlFile) ? "" : " -UrlFile \"" + urlFile + "\"") : "");
    }

    private static int FreePort()
    {
        TcpListener l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static byte[] ReadResource(string name)
    {
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        {
            if (s == null) throw new InvalidOperationException("Resource missing: " + name);
            using (MemoryStream ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
    }

    private static string InstanceFile
    {
        get { return Path.Combine(AppEnv.DataDir, "serversync.url"); }
    }

    public static bool ShowRunningInstance()
    {
        try
        {
            if (!File.Exists(InstanceFile)) return false;
            string url = File.ReadAllText(InstanceFile).Trim();
            if (url.Length == 0) return false;
            Browser.Open(url);
            return true;
        }
        catch (Exception) { return false; }
    }

    private void OpenWindow(string url)
    {
        windowStart = DateTime.Now;
        window = Browser.Open(url);
    }

    private void Handle(HttpListenerContext ctx)
    {
        HttpListenerRequest req = ctx.Request;
        string path = req.Url.AbsolutePath;
        try
        {
            if (path == "/" || path == "/index.html")
            {
                Send(ctx, 200, html, "text/html; charset=utf-8");
                return;
            }
            string given = req.Headers["X-Token"];
            if (string.IsNullOrEmpty(given)) given = req.QueryString["t"];
            if (given != token) { SendJson(ctx, 403, Obj("error", "forbidden")); return; }
            if (path != "/api/bye") lastPing = DateTime.Now;

            if (path == "/api/ping")
            {
                firstPingSeen = true;
                byeAt = DateTime.MinValue;
                Dictionary<string, object> r = Obj("ok", true);
                r["gameRunning"] = AppEnv.GameRunning();
                r["lang"] = Lang();
                r["stale"] = StaleIds();
                r["update"] = Updater.Available;
                r["version"] = Updater.CurrentText;
                SendJson(ctx, 200, r);
            }
            else if (path == "/api/state") SendJson(ctx, 200, State());
            else if (path == "/api/plan") SendJson(ctx, 200, PlanJson(req.QueryString["id"]));
            else if (path == "/api/job") SendJson(ctx, 200, JobJson());
            else if (path == "/api/suggest")
            {
                Dictionary<string, object> body = ReadBody(req);
                string user = AppEnv.GetString(body, "user");
                string pass = AppEnv.GetString(body, "pass");
                string sid = AppEnv.GetString(body, "id");
                if (string.IsNullOrEmpty(pass) && !string.IsNullOrEmpty(sid) && !string.IsNullOrEmpty(user))
                {
                    ServerEntry known = cfg.Servers.FirstOrDefault(x => x.Id == sid);
                    if (known != null) pass = known.PlainPassword();
                }
                string url = AppEnv.GetString(body, "url");
                string name = AppEnv.GetString(body, "name");
                System.Threading.Thread th = new System.Threading.Thread(() =>
                {
                    try
                    {
                        string map = ServerPage.FindMapTitle(url, user, pass);
                        Dictionary<string, object> r = Obj("path", AppEnv.SuggestTarget(name, map));
                        r["map"] = map;
                        SendJson(ctx, 200, r);
                    }
                    catch (Exception ex)
                    {
                        try { SendJson(ctx, 200, Obj("path", AppEnv.SuggestTarget(name, null))); } catch (Exception) { }
                        AppEnv.Log("ServerSync", "Vorschlag: " + ex.Message);
                    }
                });
                th.IsBackground = true;
                th.Start();
            }
            else if (path == "/api/pick")
            {
                Dictionary<string, object> body = ReadBody(req);
                string title = AppEnv.GetString(body, "title");
                string start = AppEnv.GetString(body, "start");
                System.Threading.Thread th = new System.Threading.Thread(() =>
                {
                    try { SendJson(ctx, 200, Obj("path", FolderPicker.Pick(title, start))); }
                    catch (Exception ex)
                    {
                        AppEnv.Log("ServerSync", "Ordnerauswahl: " + ex.Message);
                        try { SendJson(ctx, 500, Obj("error", "unexpected")); } catch (Exception) { }
                    }
                });
                th.SetApartmentState(System.Threading.ApartmentState.STA);
                th.IsBackground = true;
                th.Start();
            }
            else if (path == "/api/library")
            {
                Dictionary<string, object> body = ReadBody(req);
                SetLibrary(AppEnv.GetString(body, "path"));
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/server/save")
            {
                Dictionary<string, object> body = ReadBody(req);
                ServerEntry s = SaveServer(AppEnv.GetString(body, "id"), AppEnv.GetString(body, "name"), AppEnv.GetString(body, "url"), AppEnv.GetString(body, "target"), AppEnv.GetString(body, "user"), body.ContainsKey("pass") ? AppEnv.GetString(body, "pass") : null);
                Dictionary<string, object> r = State();
                r["savedId"] = s.Id;
                SendJson(ctx, 200, r);
            }
            else if (path == "/api/server/delete")
            {
                Dictionary<string, object> body = ReadBody(req);
                EnsureIdle();
                string id = AppEnv.GetString(body, "id");
                ServerEntry s = cfg.Find(id);
                lock (Config.Sync) cfg.Servers.Remove(s);
                plans.Remove(id);
                pushPlans.Remove(id);
                cfg.Save();
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/savegames")
            {
                List<object> list = new List<object>();
                foreach (SavegameInfo sg in Savegame.ListLocal()) list.Add(SavegameJson(sg));
                Dictionary<string, object> r = Obj("savegames", list);
                r["docsDir"] = AppEnv.GameDocumentsDir;
                SendJson(ctx, 200, r);
            }
            else if (path == "/api/savegame/inspect")
            {
                Dictionary<string, object> body = ReadBody(req);
                SavegameInfo sg = Savegame.Read(AppEnv.GetString(body, "path"));
                SendJson(ctx, 200, SavegameJson(sg));
            }
            else if (path == "/api/push/plan") SendJson(ctx, 200, PushPlanJson(req.QueryString["id"]));
            else if (path == "/api/push/check")
            {
                if (!cfg.PushEnabled) throw new AppError("pushDisabled", null);
                Dictionary<string, object> body = ReadBody(req);
                StartPushCheck(AppEnv.GetString(body, "id"), AppEnv.GetString(body, "savegamePath"), GetInt(body, "targetSlot", 0));
                SendJson(ctx, 200, JobJson());
            }
            else if (path == "/api/push/apply")
            {
                if (!cfg.PushEnabled) throw new AppError("pushDisabled", null);
                Dictionary<string, object> body = ReadBody(req);
                StartPushApply(
                    AppEnv.GetString(body, "id"),
                    AppEnv.GetBool(body, "uploadSavegame"),
                    GetInt(body, "targetSlot", 0),
                    AppEnv.GetBool(body, "stopIfRunning"),
                    AppEnv.GetBool(body, "startAfter"));
                SendJson(ctx, 200, JobJson());
            }
            else if (path == "/api/push/restore")
            {
                Dictionary<string, object> body = ReadBody(req);
                StartPushRestore(AppEnv.GetString(body, "id"), AppEnv.GetString(body, "backupId"));
                SendJson(ctx, 200, JobJson());
            }
            else if (path == "/api/check")
            {
                Dictionary<string, object> body = ReadBody(req);
                StartCheck(AppEnv.GetString(body, "id"), AppEnv.GetBool(body, "thorough"));
                SendJson(ctx, 200, JobJson());
            }
            else if (path == "/api/apply")
            {
                Dictionary<string, object> body = ReadBody(req);
                StartApply(AppEnv.GetString(body, "id"));
                SendJson(ctx, 200, JobJson());
            }
            else if (path == "/api/job/cancel")
            {
                if (job != null) job.Cancel = true;
                SendJson(ctx, 200, JobJson());
            }
            else if (path == "/api/activate")
            {
                Dictionary<string, object> body = ReadBody(req);
                Activate(AppEnv.GetString(body, "id"));
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/override")
            {
                Dictionary<string, object> body = ReadBody(req);
                string dir = AppEnv.GetString(body, "path");
                if (!string.IsNullOrEmpty(dir))
                {
                    dir = AppEnv.NormalizeDir(dir);
                    if (!Directory.Exists(dir)) throw new AppError("folderMissing", dir);
                }
                SetOverride(string.IsNullOrEmpty(dir) ? null : dir);
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/select")
            {
                string id = AppEnv.GetString(ReadBody(req), "id");
                if (cfg.Servers.Any(s => s.Id == id) && cfg.LastServer != id)
                {
                    cfg.LastServer = id;
                    cfg.Save();
                }
                SendJson(ctx, 200, Obj("ok", true));
            }
            else if (path == "/api/deactivate")
            {
                AppEnv.SetModsDirectoryOverride(cfg.PreviousOverrideKnown ? cfg.PreviousOverride : null);
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/open")
            {
                Dictionary<string, object> body = ReadBody(req);
                OpenFolder(AppEnv.GetString(body, "path"));
                SendJson(ctx, 200, Obj("ok", true));
            }
            else if (path == "/icon")
            {
                string png = IconPath(req.QueryString["id"], req.QueryString["i"], req.QueryString["mode"]);
                if (png != null) Send(ctx, 200, File.ReadAllBytes(png), "image/png");
                else SendJson(ctx, 404, Obj("error", "noIcon"));
            }
            else if (path == "/api/forget")
            {
                Dictionary<string, object> body = ReadBody(req);
                EnsureIdle();
                ServerEntry fs = cfg.Find(AppEnv.GetString(body, "id"));
                string prefix = ServerPage.BaseUrl(fs.Url) + "|";
                bool all = AppEnv.GetBool(body, "all");
                HashSet<string> files = new HashSet<string>(AppEnv.GetStrings(body, "mods"), StringComparer.OrdinalIgnoreCase);
                int removed = 0;
                lock (Config.Sync)
                {
                    foreach (string k in cfg.ServerHashes.Keys.ToList())
                    {
                        if (!k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string file = k.Substring(prefix.Length).Split('|')[0];
                        if (!all && !files.Contains(file)) continue;
                        cfg.ServerHashes.Remove(k);
                        removed++;
                    }
                }
                cfg.Save();
                SendJson(ctx, 200, Obj("removed", removed));
            }
            else if (path == "/api/settings/language")
            {
                Dictionary<string, object> body = ReadBody(req);
                string l = AppEnv.GetString(body, "lang");
                lock (Config.Sync) cfg.Language = (l == "de" || l == "en" || l == "fr") ? l : null;
                cfg.Save();
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/settings/push")
            {
                Dictionary<string, object> body = ReadBody(req);
                bool enabled = AppEnv.GetBool(body, "enabled");
                lock (Config.Sync) cfg.PushEnabled = enabled;
                cfg.Save();
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/settings/launchargs")
            {
                string a = AppEnv.GetString(ReadBody(req), "args");
                a = a == null ? null : a.Replace("\r", " ").Replace("\n", " ").Trim();
                lock (Config.Sync) cfg.LaunchArgs = string.IsNullOrEmpty(a) ? null : a;
                cfg.Save();
                SendJson(ctx, 200, State());
            }
            else if (path == "/api/launch")
            {
                string install = AppEnv.FindInstallPath();
                string exe = AppEnv.GameExe(install);
                string args = cfg.LaunchArgs;
                try
                {
                    if (AppEnv.IsStoreVersion)
                    {
                        string app = AppEnv.StoreAppId();
                        if (app == null) throw new Exception("appxmanifest.xml");
                        Process.Start("explorer.exe", @"shell:AppsFolder\" + app);
                    }
                    else if (exe != null && !AppEnv.IsSteamInstall(install))
                    {
                        ProcessStartInfo psi = new ProcessStartInfo(exe);
                        psi.WorkingDirectory = install;
                        if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
                        Process.Start(psi);
                    }
                    else
                    {
                        string steam = AppEnv.SteamExe();
                        if (!string.IsNullOrEmpty(args) && steam != null) Process.Start(steam, "-applaunch 2300320 " + args);
                        else Process.Start("steam://rungameid/2300320");
                    }
                }
                catch (Exception ex) { throw new AppError("launchFailed", ex.Message); }
                SendJson(ctx, 200, Obj("ok", true));
            }
            else if (path == "/api/update")
            {
                EnsureIdle();
                Updater.Install();
                SendJson(ctx, 200, Obj("ok", true));
                restart = true;
                running = false;
            }
            else if (path == "/api/bye")
            {
                byeAt = DateTime.Now;
                SendJson(ctx, 200, Obj("ok", true));
            }
            else if (path == "/api/browsers") SendJson(ctx, 200, BrowserList());
            else if (path == "/api/browser")
            {
                if (job != null && !job.Finished)
                {
                    if (job.Kind == "check" || job.Kind == "verify" || job.Kind == "pushcheck")
                    {
                        job.Cancel = true;
                        for (int w = 0; w < 20 && !job.Finished; w++) System.Threading.Thread.Sleep(50);
                    }
                    else
                    {
                        throw new AppError("busy", null);
                    }
                }
                Dictionary<string, object> body = ReadBody(req);
                string id = AppEnv.GetString(body, "id");
                if (string.IsNullOrEmpty(id)) id = Browser.Auto;
                Browser.Choice = id;
                AppEnv.Log("Browser", "Auswahl: " + id);
                SendJson(ctx, 200, Obj("ok", true));
                restart = AppEnv.GetBool(body, "reopen");
                if (restart) running = false;
            }
            else if (path == "/api/quit")
            {
                SendJson(ctx, 200, Obj("ok", true));
                running = false;
            }
            else SendJson(ctx, 404, Obj("error", "unknown"));
        }
        catch (Exception ex)
        {
            AppError ae = ex as AppError;
            AppEnv.Log("ServerSync", "Fehler bei " + path + ": " + ex.Message);
            Dictionary<string, object> err = Obj("error", ae != null ? ae.Code : "unexpected");
            err["arg"] = ae != null ? ae.Arg : ex.Message;
            try { SendJson(ctx, 500, err); } catch (Exception) { }
        }
    }

    private static Dictionary<string, object> BrowserList()
    {
        List<object> list = new List<object>();
        foreach (BrowserInfo b in Browser.Installed())
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Id"] = b.Id;
            d["Name"] = b.Name;
            d["AppWindow"] = b.AppWindow;
            list.Add(d);
        }
        BrowserInfo def = Browser.DefaultBrowser();
        Dictionary<string, object> r = Obj("list", list);
        r["choice"] = Browser.Choice;
        r["defaultName"] = def == null ? null : def.Name;
        r["defaultApp"] = def != null && def.AppWindow;
        return r;
    }

    private static Dictionary<string, object> Obj(string key, object value)
    {
        Dictionary<string, object> d = new Dictionary<string, object>();
        d[key] = value;
        return d;
    }

    private static Dictionary<string, object> ReadBody(HttpListenerRequest req)
    {
        using (StreamReader reader = new StreamReader(req.InputStream, Encoding.UTF8))
        {
            string text = reader.ReadToEnd();
            if (string.IsNullOrEmpty(text)) return new Dictionary<string, object>();
            return AppEnv.Json.DeserializeObject(text) as Dictionary<string, object> ?? new Dictionary<string, object>();
        }
    }

    private static void Send(HttpListenerContext ctx, int status, byte[] body, string contentType)
    {
        HttpListenerResponse res = ctx.Response;
        res.StatusCode = status;
        res.ContentType = contentType;
        res.Headers.Add("Cache-Control", contentType == "image/png" ? "max-age=86400" : "no-store");
        res.ContentLength64 = body.Length;
        res.OutputStream.Write(body, 0, body.Length);
        res.OutputStream.Close();
    }

    private static void SendJson(HttpListenerContext ctx, int status, object obj)
    {
        Send(ctx, status, Encoding.UTF8.GetBytes(AppEnv.Json.Serialize(obj)), "application/json; charset=utf-8");
    }

    private void EnsureIdle()
    {
        if (job != null && !job.Finished) throw new AppError("busy", null);
    }

    private string Lang()
    {
        string l = cfg.Language;
        return (l == "de" || l == "en" || l == "fr") ? l : uiLang;
    }

    private static void TargetUsage(string dir, out int count, out long total, out long extra)
    {
        count = 0;
        total = 0;
        extra = 0;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        foreach (string f in Directory.GetFiles(dir, "*.zip"))
        {
            long len;
            try { len = new FileInfo(f).Length; } catch (Exception) { continue; }
            count++;
            total += len;
            if (NativeLinks.LinkCount(f) <= 1) extra += len;
        }
    }

    private Dictionary<string, object> State()
    {
        string active = AppEnv.ActiveModsDirectoryOverride();
        List<object> servers = new List<object>();
        foreach (ServerEntry s in cfg.Servers)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Id"] = s.Id;
            d["Name"] = s.Name;
            d["Url"] = s.Url;
            d["Target"] = s.Target;
            d["LastCheck"] = s.LastCheck;
            d["Username"] = s.Username;
            d["HasPassword"] = !string.IsNullOrEmpty(s.Password);
            d["TargetExists"] = !string.IsNullOrEmpty(s.Target) && Directory.Exists(s.Target);
            d["Synced"] = !string.IsNullOrEmpty(s.Target) && Sync.HasMarker(s.Target);
            d["SameVolume"] = NativeLinks.SameVolume(cfg.Library, s.Target);
            d["IsActive"] = AppEnv.SamePath(active, s.Target);
            d["HasPlan"] = plans.ContainsKey(s.Id);
            int uc;
            long ut, ux;
            TargetUsage(s.Target, out uc, out ut, out ux);
            d["UsageCount"] = uc;
            d["UsageTotal"] = ut;
            d["UsageExtra"] = ux;
            d["LatestBackup"] = BackupJson(PushBackup.LatestForServer(s.Id));
            servers.Add(d);
        }
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["lang"] = Lang();
        r["pushEnabled"] = cfg.PushEnabled;
        r["gameRunning"] = AppEnv.GameRunning();
        r["library"] = cfg.Library;
        r["dataDir"] = AppEnv.DataDir;
        r["defaultModsDir"] = Path.Combine(AppEnv.GameDocumentsDir, "mods");
        r["langSetting"] = cfg.Language ?? "";
        r["launchArgs"] = cfg.LaunchArgs ?? "";
        r["storeVersion"] = AppEnv.IsStoreVersion;
        r["libraryExists"] = !string.IsNullOrEmpty(cfg.Library) && Directory.Exists(cfg.Library);
        r["store"] = string.IsNullOrEmpty(cfg.Library) ? null : Sync.StoreDir(cfg.Library);
        r["activeOverride"] = active;
        r["gameSettingsFound"] = File.Exists(AppEnv.GameSettingsPath);
        r["canRestore"] = cfg.PreviousOverrideKnown && cfg.Servers.Any(s => AppEnv.SamePath(active, s.Target));
        r["previousOverride"] = cfg.PreviousOverride;
        r["lastServer"] = cfg.LastServer;
        r["servers"] = servers;
        r["job"] = job == null ? null : JobJson();
        return r;
    }

    private void SetLibrary(string path)
    {
        EnsureIdle();
        string dir = AppEnv.NormalizeDir(path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) throw new AppError("libraryMissing", path);
        foreach (ServerEntry s in cfg.Servers)
        {
            if (AppEnv.SamePath(s.Target, dir) || AppEnv.IsInside(dir, s.Target)) throw new AppError("libraryIsTarget", s.Name);
        }
        lock (Config.Sync) cfg.Library = dir;
        plans.Clear();
        cfg.Save();
    }

    private ServerEntry SaveServer(string id, string name, string url, string target, string user, string pass)
    {
        EnsureIdle();
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new AppError("nameEmpty", null);
        string baseUrl = ServerPage.BaseUrl(url);
        string tgt = AppEnv.NormalizeDir(target);
        Sync.ValidateFolders(cfg.Library, tgt);
        foreach (ServerEntry other in cfg.Servers)
        {
            if (other.Id != id && AppEnv.SamePath(other.Target, tgt)) throw new AppError("targetUsed", other.Name);
        }
        ServerEntry s;
        if (string.IsNullOrEmpty(id))
        {
            s = new ServerEntry();
            s.Id = Guid.NewGuid().ToString("N").Substring(0, 10);
            lock (Config.Sync) cfg.Servers.Add(s);
        }
        else
        {
            s = cfg.Find(id);
            if (!AppEnv.SamePath(s.Target, tgt) || s.Url != baseUrl) plans.Remove(s.Id);
            if (s.Url != baseUrl) pushPlans.Remove(s.Id);
        }
        lock (Config.Sync)
        {
            s.Name = name;
            s.Url = baseUrl;
            s.Target = tgt;
            s.Username = string.IsNullOrEmpty(user) ? null : user.Trim();
            if (s.Username == null) s.Password = null;
            else if (pass != null) s.SetPassword(pass);
        }
        cfg.Save();
        return s;
    }

    private List<string> StaleIds()
    {
        List<string> ids = new List<string>();
        if (job != null && !job.Finished) return ids;
        lock (plans)
        {
            foreach (ServerEntry s in cfg.Servers)
            {
                string stamp;
                if (!plans.ContainsKey(s.Id) || !stamps.TryGetValue(s.Id, out stamp)) continue;
                if (Sync.TargetStamp(s.Target) != stamp) ids.Add(s.Id);
            }
        }
        return ids;
    }

    private void StartCheck(string id, bool thorough)
    {
        EnsureIdle();
        ServerEntry s = cfg.Find(id);
        Job j = new Job();
        j.Kind = thorough ? "verify" : "check";
        j.ServerId = id;
        job = j;
        Task.Factory.StartNew(() =>
        {
            try
            {
                s.ApplyLogin();
                Plan p = Sync.Check(cfg, s, thorough, j);
                lock (plans) plans[id] = p;
            }
            catch (Exception ex) { j.Fail(ex); AppEnv.Log("Pruefen", s.Name + ": " + ex.Message); }
            finally
            {
                try { cfg.Save(); } catch (Exception) { }
                lock (plans) stamps[id] = Sync.TargetStamp(s.Target);
                j.Finished = true;
            }
        }, TaskCreationOptions.LongRunning);
    }

    private void StartApply(string id)
    {
        EnsureIdle();
        ServerEntry s = cfg.Find(id);
        Plan p;
        lock (plans) if (!plans.TryGetValue(id, out p)) throw new AppError("noPlan", null);
        Job j = new Job();
        j.Kind = "apply";
        j.ServerId = id;
        job = j;
        Task.Factory.StartNew(() =>
        {
            try
            {
                s.ApplyLogin();
                Sync.Apply(cfg, s, p, j);
                j.Step("recheck", 1);
                Plan fresh = Sync.Check(cfg, s, false, j);
                lock (plans) plans[id] = fresh;
            }
            catch (Exception ex)
            {
                j.Fail(ex);
                AppEnv.Log("Abgleich", s.Name + ": " + ex.Message);
                lock (plans) plans.Remove(id);
            }
            finally
            {
                try { cfg.Save(); } catch (Exception) { }
                lock (plans) stamps[id] = Sync.TargetStamp(s.Target);
                j.Finished = true;
            }
        }, TaskCreationOptions.LongRunning);
    }

    private Dictionary<string, object> JobJson()
    {
        Job j = job;
        if (j == null) return null;
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["Kind"] = j.Kind;
        d["ServerId"] = j.ServerId;
        d["Phase"] = j.Phase;
        d["Done"] = j.Done;
        d["Total"] = j.Total;
        d["Current"] = j.Current;
        d["BytesDone"] = j.BytesDone;
        d["BytesTotal"] = j.BytesTotal;
        d["Finished"] = j.Finished;
        d["Cancel"] = j.Cancel;
        d["ErrorCode"] = j.ErrorCode;
        d["ErrorArg"] = j.ErrorArg;
        d["Compared"] = j.Compared;
        d["Identical"] = j.Identical;
        d["Saved"] = j.Saved;
        d["SavedBytes"] = j.SavedBytes;
        return d;
    }

    private Dictionary<string, object> PlanJson(string id)
    {
        ServerEntry s = cfg.Find(id);
        Plan p;
        lock (plans) if (!plans.TryGetValue(id, out p)) return Obj("none", true);
        List<object> rows = new List<object>();
        for (int i = 0; i < p.Rows.Count; i++)
        {
            PlanRow r = p.Rows[i];
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["I"] = i;
            d["ModName"] = r.ModName;
            d["FileName"] = r.FileName;
            d["Title"] = r.Title;
            d["Version"] = r.Version;
            d["Author"] = r.Author;
            d["ModHub"] = r.ModHub;
            d["Bytes"] = r.Bytes;
            d["Status"] = r.Status;
            d["LocalVersion"] = r.LocalVersion;
            d["Verified"] = r.Verified;
            d["InTarget"] = r.InTarget;
            d["IsDir"] = r.IsDir;
            d["RemoveMode"] = r.RemoveMode;
            d["ErrorCode"] = r.ErrorCode;
            d["ErrorArg"] = r.ErrorArg;
            d["HasIcon"] = r.IconPath != null;
            d["SourceFolder"] = r.Status == "link" && r.Source != null ? SourceLabel(p.Library, r.Source) : null;
            d["IsMap"] = r.IsMap;
            rows.Add(d);
        }
        Dictionary<string, object> res = new Dictionary<string, object>();
        res["ServerId"] = s.Id;
        res["Target"] = p.Target;
        res["Library"] = p.Library;
        res["SameVolume"] = p.SameVolume;
        res["Thorough"] = p.Thorough;
        res["ForeignTarget"] = p.ForeignTarget;
        res["ServerTotal"] = p.ServerTotal;
        res["InactiveOnServer"] = p.InactiveOnServer;
        res["CanManage"] = p.CanManage;
        res["DlcKnown"] = p.DlcKnown;
        res["Dlcs"] = p.Dlcs;
        res["Created"] = p.Created.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        res["DownloadBytes"] = p.Rows.Where(r => r.Status == "download" || r.Status == "update" || r.Status == "check").Sum(r => Math.Max(0, r.Bytes));
        res["MapModName"] = p.MapModName;
        res["MapTitle"] = p.MapTitle;
        res["MapTitles"] = p.MapTitles;
        res["RunningMap"] = p.RunningMap;
        res["RunningSlot"] = p.RunningSlot;
        res["RunningMatched"] = p.RunningMatched;
        res["MapCount"] = p.MapCount;
        res["MapsRootKnown"] = p.MapsRootKnown;
        res["TargetHasMap"] = p.TargetHasMap;
        res["MapsRoot"] = AppEnv.MapsRoot;
        res["MapFolders"] = p.MapFolders;
        res["TargetOtherMaps"] = p.TargetOtherMaps;
        res["Rows"] = rows;
        return res;
    }

    private string SourceLabel(string library, string file)
    {
        string dir = Path.GetDirectoryName(file);
        foreach (ServerEntry s in cfg.Servers) if (AppEnv.SamePath(dir, s.Target)) return s.Name;
        return RelativeFolder(library, file);
    }

    private static string RelativeFolder(string library, string file)
    {
        string dir = Path.GetDirectoryName(file);
        if (AppEnv.SamePath(dir, library)) return ".";
        if (AppEnv.IsInside(dir, library)) return AppEnv.NormalizeDir(dir).Substring(AppEnv.NormalizeDir(library).Length + 1);
        return dir;
    }

    private void Activate(string id)
    {
        ServerEntry s = cfg.Find(id);
        if (string.IsNullOrEmpty(s.Target) || !Sync.HasMarker(s.Target)) throw new AppError("notSynced", null);
        SetOverride(s.Target);
    }

    private void SetOverride(string dir)
    {
        string current = AppEnv.ActiveModsDirectoryOverride();
        bool currentIsServer = cfg.Servers.Any(x => AppEnv.SamePath(current, x.Target));
        AppEnv.SetModsDirectoryOverride(dir);
        if (!currentIsServer && !AppEnv.SamePath(current, dir))
        {
            lock (Config.Sync)
            {
                cfg.PreviousOverride = current;
                cfg.PreviousOverrideKnown = true;
            }
            cfg.Save();
        }
    }

    private void OpenFolder(string path)
    {
        string dir = AppEnv.NormalizeDir(path);
        string backupsRoot = AppEnv.NormalizeDir(PushBackup.BackupsRoot);
        bool allowed = AppEnv.SamePath(dir, AppEnv.DataDir) || AppEnv.SamePath(dir, cfg.Library) || (cfg.Library != null && AppEnv.SamePath(dir, Sync.StoreDir(cfg.Library))) || AppEnv.SamePath(dir, backupsRoot) || AppEnv.IsInside(dir, backupsRoot) || cfg.Servers.Any(s => AppEnv.SamePath(dir, s.Target));
        if (!allowed || !Directory.Exists(dir)) throw new AppError("folderMissing", path);
        FolderPicker.OpenFolderInFront(dir);
    }

    private static int GetInt(Dictionary<string, object> d, string key, int fallback)
    {
        string s = AppEnv.GetString(d, key);
        int v;
        if (!string.IsNullOrEmpty(s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
        return fallback;
    }

    private void StartPushCheck(string id, string savegamePath, int targetSlot)
    {
        EnsureIdle();
        ServerEntry s = cfg.Find(id);
        Job j = new Job();
        j.Kind = "pushcheck";
        j.ServerId = id;
        job = j;
        Task.Factory.StartNew(() =>
        {
            try
            {
                s.ApplyLogin();
                PushPlan p = Sync.CheckPush(cfg, s, savegamePath, targetSlot, j);
                lock (pushPlans) pushPlans[id] = p;
            }
            catch (Exception ex) { j.Fail(ex); AppEnv.Log("PushPruefen", s.Name + ": " + ex.Message); }
            finally
            {
                try { cfg.Save(); } catch (Exception) { }
                j.Finished = true;
            }
        }, TaskCreationOptions.LongRunning);
    }

    private static Dictionary<string, object> BackupJson(PushBackupInfo b)
    {
        if (b == null) return null;
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["Id"] = b.Id;
        d["Created"] = b.Created;
        d["Dir"] = b.Dir;
        d["TargetSlot"] = b.TargetSlot;
        d["ReplacedCount"] = b.ReplacedMods != null ? b.ReplacedMods.Count : 0;
        d["SlotWasOccupied"] = b.SlotWasOccupied;
        d["Mutated"] = b.Mutated;
        d["Completed"] = b.Completed;
        d["Restored"] = b.Restored;
        d["FailedStep"] = b.FailedStep;
        d["FailureMessage"] = b.FailureMessage;
        return d;
    }

    private void StartPushApply(string id, bool uploadSavegame, int targetSlot, bool stopIfRunning, bool startAfter)
    {
        EnsureIdle();
        ServerEntry s = cfg.Find(id);
        PushBackupInfo pending = PushBackup.PendingFailedForServer(id);
        if (pending != null) throw new AppError("pendingRestoreRequired", pending.Id);
        PushPlan p;
        lock (pushPlans) if (!pushPlans.TryGetValue(id, out p)) throw new AppError("noPlan", null);
        int slot = targetSlot >= 1 && targetSlot <= 20 ? targetSlot : p.TargetSlot;
        Job j = new Job();
        j.Kind = "pushapply";
        j.ServerId = id;
        job = j;
        Task.Factory.StartNew(() =>
        {
            try
            {
                s.ApplyLogin();
                Sync.ApplyPush(cfg, s, p, uploadSavegame, slot, stopIfRunning, startAfter, j);
                lock (plans) plans.Remove(id);
                PushPlan fresh = Sync.CheckPush(cfg, s, p.Savegame.Path, slot, j);
                lock (pushPlans) pushPlans[id] = fresh;
            }
            catch (Exception ex)
            {
                j.Fail(ex);
                AppEnv.Log("Push", s.Name + ": " + ex.Message);
            }
            finally
            {
                try { cfg.Save(); } catch (Exception) { }
                j.Finished = true;
            }
        }, TaskCreationOptions.LongRunning);
    }

    private void StartPushRestore(string id, string backupId)
    {
        EnsureIdle();
        ServerEntry s = cfg.Find(id);
        PushBackupInfo b = !string.IsNullOrEmpty(backupId) ? PushBackup.Load(backupId) : PushBackup.LatestForServer(id);
        if (b == null || !string.Equals(b.ServerId, id, StringComparison.OrdinalIgnoreCase))
            throw new AppError("backupMissing", backupId ?? "");
        Job j = new Job();
        j.Kind = "pushrestore";
        j.ServerId = id;
        job = j;
        Task.Factory.StartNew(() =>
        {
            try
            {
                s.ApplyLogin();
                Sync.RestorePush(cfg, s, b, j);
                lock (plans) plans.Remove(id);
                lock (pushPlans) pushPlans.Remove(id);
            }
            catch (Exception ex)
            {
                j.Fail(ex);
                AppEnv.Log("PushRestore", s.Name + ": " + ex.Message);
            }
            finally
            {
                try { cfg.Save(); } catch (Exception) { }
                j.Finished = true;
            }
        }, TaskCreationOptions.LongRunning);
    }

    private static Dictionary<string, object> SavegameJson(SavegameInfo sg)
    {
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["Path"] = sg.Path;
        d["FolderName"] = sg.FolderName;
        d["SlotNumber"] = sg.SlotNumber;
        d["Name"] = sg.Name;
        d["MapId"] = sg.MapId;
        d["MapTitle"] = sg.MapTitle;
        d["MapModName"] = sg.MapModName;
        d["SaveDate"] = sg.SaveDate;
        d["TotalBytes"] = sg.TotalBytes;
        d["FileCount"] = sg.FileCount;
        d["SubfolderCount"] = sg.SubfolderCount;
        d["ModCount"] = sg.Mods.Count;
        d["DlcCount"] = sg.Mods.Count(m => m.IsDlc);
        return d;
    }

    private Dictionary<string, object> PushPlanJson(string id)
    {
        ServerEntry s = cfg.Find(id);
        PushPlan p;
        lock (pushPlans) if (!pushPlans.TryGetValue(id, out p)) return Obj("none", true);
        List<object> rows = new List<object>();
        for (int i = 0; i < p.Rows.Count; i++)
        {
            PushRow r = p.Rows[i];
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["I"] = i;
            d["ModName"] = r.ModName;
            d["FileName"] = r.FileName;
            d["Title"] = r.Title;
            d["SaveVersion"] = r.SaveVersion;
            d["LocalVersion"] = r.LocalVersion;
            d["ServerVersion"] = r.ServerVersion;
            d["LocalBytes"] = r.LocalBytes;
            d["ServerBytes"] = r.ServerBytes;
            d["Status"] = r.Status;
            d["HasIcon"] = r.IconPath != null;
            d["IsMap"] = r.IsMap;
            d["IsDlc"] = r.IsDlc;
            d["Required"] = r.Required;
            d["ServerActive"] = r.ServerActive;
            rows.Add(d);
        }
        List<object> slots = new List<object>();
        if (p.ServerSlots != null)
        {
            foreach (ServerSlotInfo sl in p.ServerSlots)
            {
                Dictionary<string, object> sd = new Dictionary<string, object>();
                sd["Slot"] = sl.Slot;
                sd["Name"] = sl.Name;
                sd["Map"] = sl.Map;
                sd["Date"] = sl.Date;
                sd["Occupied"] = sl.Occupied;
                sd["Known"] = sl.Known;
                sd["IsRunning"] = sl.IsRunning;
                slots.Add(sd);
            }
        }
        Dictionary<string, object> res = new Dictionary<string, object>();
        res["ServerId"] = s.Id;
        res["Savegame"] = SavegameJson(p.Savegame);
        res["TargetSlot"] = p.TargetSlot;
        res["ServerActiveSlot"] = p.ServerActiveSlot;
        res["ServerOnline"] = p.ServerOnline;
        res["CanManageMods"] = p.CanManageMods;
        res["CanManageSavegames"] = p.CanManageSavegames;
        res["CanControlServer"] = p.CanControlServer;
        res["ServerSlots"] = slots;
        res["UploadBytes"] = p.UploadBytes;
        res["Created"] = p.Created.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        res["LatestBackup"] = BackupJson(PushBackup.LatestForServer(s.Id));
        res["Rows"] = rows;
        return res;
    }

    private string IconPath(string id, string index, string mode)
    {
        string file = null;
        int i;
        if (id == null || !int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out i) || i < 0) return null;
        if (string.Equals(mode, "push", StringComparison.OrdinalIgnoreCase))
        {
            PushPlan pp;
            lock (pushPlans) if (!pushPlans.TryGetValue(id, out pp) || i >= pp.Rows.Count) return null;
            file = pp.Rows[i].IconPath;
        }
        else
        {
            Plan p;
            lock (plans) if (!plans.TryGetValue(id, out p) || i >= p.Rows.Count) return null;
            file = p.Rows[i].IconPath;
        }
        if (file == null || !File.Exists(file)) return null;
        ZipInfo zi = Sync.ReadZip(file);
        return Icons.ModIconPng(file, false, zi.IconFilename);
    }
}
