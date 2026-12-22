using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class ServerSlotInfo
{
    public int Slot;
    public string Name;
    public string Map;
    public string Date;
    public bool Occupied;
    public bool Known;
    public bool IsRunning;
    public string DownloadUrl;
}

internal sealed class ServerAdminStatus
{
    public bool CanManageMods;
    public bool CanManageSavegames;
    public bool CanControlServer;
    public bool IsOnline;
    public int ActiveSlot;
    public string RunningMap;
    public string RunningSlotText;
    public List<ServerSlotInfo> Slots = new List<ServerSlotInfo>();
}

internal static class ServerAdmin
{
    private sealed class HtmlControl
    {
        public string Tag;
        public string Type;
        public string Name;
        public string Value;
        public string Text;
        public bool Checked;
        public bool Disabled;
        public int Pos;
    }

    private sealed class HtmlOption
    {
        public string Value;
        public string Text;
        public bool Selected;
    }

    private sealed class HtmlSelect
    {
        public string Name;
        public bool Disabled;
        public int Pos;
        public List<HtmlOption> Options = new List<HtmlOption>();

        public HtmlOption SelectedOption()
        {
            foreach (HtmlOption o in Options) if (o.Selected) return o;
            return Options.Count > 0 ? Options[0] : null;
        }
    }

    private sealed class HtmlForm
    {
        public string Action;
        public string Method;
        public string Enctype;
        public string RawHtml;
        public int StartPos;
        public List<HtmlControl> Controls = new List<HtmlControl>();
        public List<HtmlSelect> Selects = new List<HtmlSelect>();

        public HtmlControl FindSubmit(Func<HtmlControl, bool> predicate)
        {
            foreach (HtmlControl c in Controls)
            {
                bool isSubmit = (c.Tag == "input" && (c.Type == "submit" || c.Type == "image")) ||
                                (c.Tag == "button" && (string.IsNullOrEmpty(c.Type) || c.Type == "submit"));
                if (!isSubmit || c.Disabled) continue;
                if (predicate(c)) return c;
            }
            return null;
        }

        public HtmlControl FindFileInput(string preferredName)
        {
            if (!string.IsNullOrEmpty(preferredName))
            {
                foreach (HtmlControl c in Controls)
                {
                    if (c.Tag == "input" && c.Type == "file" && string.Equals(c.Name, preferredName, StringComparison.OrdinalIgnoreCase))
                        return c;
                }
            }
            foreach (HtmlControl c in Controls)
            {
                if (c.Tag == "input" && c.Type == "file") return c;
            }
            return null;
        }

        public List<KeyValuePair<string, string>> HiddenFields()
        {
            List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
            foreach (HtmlControl c in Controls)
            {
                if (c.Tag == "input" && c.Type == "hidden" && !string.IsNullOrEmpty(c.Name) && !c.Disabled)
                    fields.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? ""));
            }
            return fields;
        }

        public List<HtmlControl> Checkboxes()
        {
            List<HtmlControl> list = new List<HtmlControl>();
            foreach (HtmlControl c in Controls)
            {
                if (c.Tag == "input" && c.Type == "checkbox" && !string.IsNullOrEmpty(c.Name) && !c.Disabled)
                    list.Add(c);
            }
            return list;
        }
    }

    private static readonly Regex FormRegex = new Regex(@"<form\b([^>]*)>(.*?)</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex AttrRegex = new Regex(@"([a-zA-Z_:][-a-zA-Z0-9_:.]*)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+)))?", RegexOptions.Singleline);
    private static readonly Regex InputRegex = new Regex(@"<input\b([^>]*)/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex ButtonRegex = new Regex(@"<button\b([^>]*)>(.*?)</button>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex SelectRegex = new Regex(@"<select\b([^>]*)>(.*?)</select>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex OptionRegex = new Regex(@"<option\b([^>]*)>(.*?)</option>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex TagStripRegex = new Regex(@"<[^>]+>", RegexOptions.Singleline);
    private static readonly Regex AlertBoxRegex = new Regex(@"<div[^>]*class=""[^""]*\b(?:alert-box\s+alert|alert\s+alert-box|error|errormsg|alert-danger)\b[^""]*""[^>]*>(.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static Dictionary<string, string> ParseAttrs(string raw)
    {
        Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(raw)) return d;
        foreach (Match m in AttrRegex.Matches(raw))
        {
            string key = m.Groups[1].Value;
            string val = null;
            if (m.Groups[2].Success) val = WebUtility.HtmlDecode(m.Groups[2].Value);
            else if (m.Groups[3].Success) val = WebUtility.HtmlDecode(m.Groups[3].Value);
            else if (m.Groups[4].Success) val = WebUtility.HtmlDecode(m.Groups[4].Value);
            else val = "";
            d[key] = val;
        }
        return d;
    }

    private static string ResolveUrl(string pageUrl, string action)
    {
        if (string.IsNullOrEmpty(action)) return pageUrl;
        action = action.Trim();
        try
        {
            Uri baseUri = new Uri(pageUrl);
            return new Uri(baseUri, action).AbsoluteUri;
        }
        catch (Exception)
        {
            return pageUrl;
        }
    }

    private static List<HtmlForm> ParseForms(string html, string pageUrl)
    {
        List<HtmlForm> forms = new List<HtmlForm>();
        if (string.IsNullOrEmpty(html)) return forms;
        foreach (Match fm in FormRegex.Matches(html))
        {
            Dictionary<string, string> fAttrs = ParseAttrs(fm.Groups[1].Value);
            HtmlForm f = new HtmlForm();
            string action;
            fAttrs.TryGetValue("action", out action);
            f.Action = ResolveUrl(pageUrl, action);
            string method;
            fAttrs.TryGetValue("method", out method);
            f.Method = string.IsNullOrEmpty(method) ? "GET" : method.ToUpperInvariant();
            string enctype;
            fAttrs.TryGetValue("enctype", out enctype);
            f.Enctype = enctype ?? "";
            f.RawHtml = fm.Groups[2].Value;
            f.StartPos = fm.Groups[2].Index;

            foreach (Match im in InputRegex.Matches(f.RawHtml))
            {
                Dictionary<string, string> a = ParseAttrs(im.Groups[1].Value);
                HtmlControl c = new HtmlControl();
                c.Tag = "input";
                string t;
                a.TryGetValue("type", out t);
                c.Type = string.IsNullOrEmpty(t) ? "text" : t.ToLowerInvariant();
                string nm;
                a.TryGetValue("name", out nm);
                c.Name = nm;
                string v;
                a.TryGetValue("value", out v);
                c.Value = v;
                c.Checked = a.ContainsKey("checked");
                c.Disabled = a.ContainsKey("disabled");
                c.Pos = im.Index;
                f.Controls.Add(c);
            }

            foreach (Match bm in ButtonRegex.Matches(f.RawHtml))
            {
                Dictionary<string, string> a = ParseAttrs(bm.Groups[1].Value);
                HtmlControl c = new HtmlControl();
                c.Tag = "button";
                string t;
                a.TryGetValue("type", out t);
                c.Type = string.IsNullOrEmpty(t) ? "submit" : t.ToLowerInvariant();
                string nm;
                a.TryGetValue("name", out nm);
                c.Name = nm;
                string v;
                a.TryGetValue("value", out v);
                c.Value = v;
                c.Text = StripTags(bm.Groups[2].Value);
                c.Disabled = a.ContainsKey("disabled");
                c.Pos = bm.Index;
                f.Controls.Add(c);
            }

            foreach (Match sm in SelectRegex.Matches(f.RawHtml))
            {
                Dictionary<string, string> a = ParseAttrs(sm.Groups[1].Value);
                HtmlSelect sel = new HtmlSelect();
                string nm;
                a.TryGetValue("name", out nm);
                sel.Name = nm;
                sel.Disabled = a.ContainsKey("disabled");
                sel.Pos = sm.Index;
                foreach (Match om in OptionRegex.Matches(sm.Groups[2].Value))
                {
                    Dictionary<string, string> oa = ParseAttrs(om.Groups[1].Value);
                    HtmlOption opt = new HtmlOption();
                    opt.Text = StripTags(om.Groups[2].Value);
                    string ov;
                    oa.TryGetValue("value", out ov);
                    opt.Value = ov != null ? ov : opt.Text;
                    opt.Selected = oa.ContainsKey("selected");
                    sel.Options.Add(opt);
                }
                f.Selects.Add(sel);
            }

            forms.Add(f);
        }
        return forms;
    }

    private static string StripTags(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        string s = TagStripRegex.Replace(html, " ");
        s = WebUtility.HtmlDecode(s);
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static bool ControlLabelContains(HtmlControl c, string word)
    {
        string combined = ((c.Name ?? "") + " " + (c.Value ?? "") + " " + (c.Text ?? "")).ToLowerInvariant();
        return combined.IndexOf(word.ToLowerInvariant(), StringComparison.Ordinal) >= 0;
    }

    private static void AddSubmit(List<KeyValuePair<string, string>> fields, HtmlControl submit)
    {
        if (submit != null && !string.IsNullOrEmpty(submit.Name))
            fields.Add(new KeyValuePair<string, string>(submit.Name, submit.Value ?? ""));
    }

    private static string ExtractResponseError(string html)
    {
        if (string.IsNullOrEmpty(html)) return null;
        foreach (Match m in AlertBoxRegex.Matches(html))
        {
            string msg = StripTags(m.Groups[1].Value);
            if (!string.IsNullOrEmpty(msg) && msg.Length < 400) return msg;
        }
        string[] phrases = new string[]
        {
            "Subfolders in savegame ZIP",
            "not allowed",
            "invalid savegame",
            "upload failed",
            "could not upload",
            "could not delete",
            "could not start",
            "could not stop",
            "failed to upload",
            "failed to start",
            "failed to stop",
            "error uploading",
            "is currently active"
        };
        string plain = StripTags(html);
        foreach (string p in phrases)
        {
            int idx = plain.IndexOf(p, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            int start = Math.Max(0, idx - 40);
            int len = Math.Min(plain.Length - start, 220);
            return plain.Substring(start, len).Trim();
        }
        return null;
    }

    private static string PostFormUrlEncoded(string baseUrl, string url, List<KeyValuePair<string, string>> fields)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < fields.Count; i++)
        {
            if (i > 0) sb.Append('&');
            sb.Append(Uri.EscapeDataString(fields[i].Key ?? ""));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(fields[i].Value ?? ""));
        }
        byte[] body = Encoding.UTF8.GetBytes(sb.ToString());

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                HttpWebRequest req = ServerPage.Request(url, 60000);
                req.Method = "POST";
                req.ServicePoint.Expect100Continue = false;
                req.ContentType = "application/x-www-form-urlencoded";
                req.ContentLength = body.Length;
                using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                using (HttpWebResponse res = (HttpWebResponse)req.GetResponse())
                using (StreamReader reader = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    string html = reader.ReadToEnd();
                    if (ServerPage.IsLoginPage(html))
                    {
                        if (attempt == 0 && ServerPage.HasLogin(baseUrl) && ServerPage.DoLogin(baseUrl)) continue;
                        throw new AppError(ServerPage.HasLogin(baseUrl) ? "loginFailed" : "adminLoginRequired", null);
                    }
                    string err = ExtractResponseError(html);
                    if (err != null) throw new AppError("serverActionFailed", err);
                    return html;
                }
            }
            catch (AppError)
            {
                throw;
            }
            catch (WebException ex)
            {
                throw new AppError("serverUnreachable", ex.Message);
            }
        }
        throw new AppError("loginFailed", null);
    }

    private static string PostFormMultipart(string baseUrl, string url, List<KeyValuePair<string, string>> fields, string fileField, string filePath, string uploadFileName, Action<long> progress, Func<bool> cancelled)
    {
        FileInfo fi = new FileInfo(filePath);
        if (!fi.Exists) throw new AppError("fileFailed", filePath);
        string safeFileName = (uploadFileName ?? fi.Name).Replace("\"", "_");
        long lastProgress = 0;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0 && lastProgress > 0 && progress != null) progress(-lastProgress);
            lastProgress = 0;

            string boundary = "----FS25ServerSync" + Guid.NewGuid().ToString("N");
            StringBuilder head = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in fields)
            {
                head.Append("--").Append(boundary).Append("\r\n");
                head.Append("Content-Disposition: form-data; name=\"").Append((kv.Key ?? "").Replace("\"", "_")).Append("\"\r\n\r\n");
                head.Append(kv.Value ?? "").Append("\r\n");
            }
            head.Append("--").Append(boundary).Append("\r\n");
            head.Append("Content-Disposition: form-data; name=\"").Append((fileField ?? "file").Replace("\"", "_")).Append("\"; filename=\"").Append(safeFileName).Append("\"\r\n");
            head.Append("Content-Type: application/zip\r\n\r\n");

            byte[] headBytes = Encoding.UTF8.GetBytes(head.ToString());
            byte[] tailBytes = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");
            long totalLen = (long)headBytes.Length + fi.Length + (long)tailBytes.Length;

            HttpWebRequest req = ServerPage.Request(url, 600000);
            req.Method = "POST";
            req.ServicePoint.Expect100Continue = false;
            req.ContentType = "multipart/form-data; boundary=" + boundary;
            req.AllowWriteStreamBuffering = false;
            req.SendChunked = false;
            req.ReadWriteTimeout = 300000;
            req.ContentLength = totalLen;

            try
            {
                using (Stream outStream = req.GetRequestStream())
                {
                    outStream.Write(headBytes, 0, headBytes.Length);
                    using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                    {
                        byte[] buffer = new byte[1 << 16];
                        int read;
                        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (cancelled != null && cancelled())
                            {
                                req.Abort();
                                throw new AppError("cancelled", null);
                            }
                            outStream.Write(buffer, 0, read);
                            lastProgress += read;
                            if (progress != null) progress(read);
                        }
                    }
                    outStream.Write(tailBytes, 0, tailBytes.Length);
                }

                using (HttpWebResponse res = (HttpWebResponse)req.GetResponse())
                using (StreamReader reader = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    string html = reader.ReadToEnd();
                    if (ServerPage.IsLoginPage(html))
                    {
                        if (attempt == 0 && ServerPage.HasLogin(baseUrl) && ServerPage.DoLogin(baseUrl)) continue;
                        throw new AppError(ServerPage.HasLogin(baseUrl) ? "loginFailed" : "adminLoginRequired", null);
                    }
                    string err = ExtractResponseError(html);
                    if (err != null) throw new AppError("uploadFailed", err);
                    return html;
                }
            }
            catch (AppError)
            {
                throw;
            }
            catch (WebException ex)
            {
                if (cancelled != null && cancelled()) throw new AppError("cancelled", null);
                throw new AppError("uploadFailed", safeFileName + ": " + ex.Message);
            }
        }
        throw new AppError("loginFailed", null);
    }

    private static bool IsStopButton(HtmlControl c)
    {
        return ControlLabelContains(c, "stop") && !ControlLabelContains(c, "start") && !ControlLabelContains(c, "restart");
    }

    private static bool IsStartButton(HtmlControl c)
    {
        return ControlLabelContains(c, "start") && !ControlLabelContains(c, "stop") && !ControlLabelContains(c, "restart");
    }

    private static bool IsSavegameSlotSelect(HtmlSelect sel)
    {
        if (sel == null || string.IsNullOrEmpty(sel.Name)) return false;
        string nm = sel.Name.ToLowerInvariant();
        if (nm.IndexOf("savegame", StringComparison.Ordinal) >= 0 || nm.IndexOf("slot", StringComparison.Ordinal) >= 0) return true;
        int matched = 0;
        foreach (HtmlOption o in sel.Options)
        {
            if (Regex.IsMatch((o.Text ?? "") + " " + (o.Value ?? ""), @"savegame\s*\d+", RegexOptions.IgnoreCase)) matched++;
        }
        return matched >= 2;
    }

    private static int ParseSlotNumber(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        Match m = Regex.Match(text, @"savegame\s*(\d+)", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            int n;
            if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
        }
        Match m2 = Regex.Match(text.Trim(), @"^(\d+)\b");
        if (m2.Success)
        {
            int n;
            if (int.TryParse(m2.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
        }
        Match m3 = Regex.Match(text.Trim(), @"\((\d+)\)\s*$");
        if (m3.Success)
        {
            int n;
            if (int.TryParse(m3.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
        }
        return 0;
    }

    public static ServerAdminStatus FetchStatus(string baseUrl)
    {
        string indexUrl = baseUrl + "index.html?lang=en";
        string modsUrl = baseUrl + "mods.html?lang=en";
        string savesUrl = baseUrl + "savegames.html?lang=en";

        string indexHtml = ServerPage.GetAuthPage(baseUrl, "index.html?lang=en");
        string modsHtml = ServerPage.GetAuthPage(baseUrl, "mods.html?lang=en");
        string savesHtml = ServerPage.GetAuthPage(baseUrl, "savegames.html?lang=en");

        ServerAdminStatus status = new ServerAdminStatus();
        status.RunningMap = ServerPage.ConfigValue(indexHtml, "Map");
        status.RunningSlotText = ServerPage.ConfigValue(indexHtml, "Savegame Slot");

        List<HtmlForm> indexForms = ParseForms(indexHtml, indexUrl);
        bool hasStop = false;
        bool hasStart = false;
        foreach (HtmlForm f in indexForms)
        {
            if (f.FindSubmit(IsStopButton) != null) hasStop = true;
            if (f.FindSubmit(IsStartButton) != null) hasStart = true;
            foreach (HtmlSelect sel in f.Selects)
            {
                if (!IsSavegameSlotSelect(sel)) continue;
                HtmlOption opt = sel.SelectedOption();
                if (opt != null)
                {
                    int n = ParseSlotNumber(opt.Text);
                    if (n <= 0) n = ParseSlotNumber(opt.Value);
                    if (n > 0) status.ActiveSlot = n;
                }
            }
        }
        status.CanControlServer = hasStop || hasStart;
        status.IsOnline = hasStop && !hasStart;
        if (status.ActiveSlot <= 0 && !string.IsNullOrEmpty(status.RunningSlotText))
            status.ActiveSlot = ParseSlotNumber(status.RunningSlotText);

        List<HtmlForm> modForms = ParseForms(modsHtml, modsUrl);
        foreach (HtmlForm f in modForms)
        {
            if (f.FindFileInput("modUpload") != null || f.FindFileInput(null) != null)
            {
                status.CanManageMods = true;
                break;
            }
        }

        List<HtmlForm> saveForms = ParseForms(savesHtml, savesUrl);
        foreach (HtmlForm f in saveForms)
        {
            if (f.FindFileInput(null) != null)
            {
                status.CanManageSavegames = true;
                break;
            }
        }

        status.Slots = ParseSlots(savesHtml, baseUrl, status.ActiveSlot, status.IsOnline, saveForms);
        return status;
    }

    private static List<ServerSlotInfo> ParseSlots(string savesHtml, string baseUrl, int activeSlot, bool isOnline, List<HtmlForm> saveForms)
    {
        Dictionary<int, ServerSlotInfo> bySlot = new Dictionary<int, ServerSlotInfo>();
        for (int i = 1; i <= 20; i++)
        {
            ServerSlotInfo s = new ServerSlotInfo();
            s.Slot = i;
            s.IsRunning = isOnline && i == activeSlot;
            bySlot[i] = s;
        }

        foreach (HtmlForm f in saveForms)
        {
            if (f.FindFileInput(null) == null) continue;
            foreach (HtmlSelect sel in f.Selects)
            {
                if (!IsSavegameSlotSelect(sel)) continue;
                foreach (HtmlOption o in sel.Options)
                {
                    int n = ParseSlotNumber(o.Value);
                    if (n <= 0) n = ParseSlotNumber(o.Text);
                    if (n < 1 || n > 20) continue;
                    ServerSlotInfo s = bySlot[n];
                    s.Known = true;
                    string txt = (o.Text ?? "").Trim();
                    bool empty = txt.IndexOf("empty", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 txt.IndexOf("leer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 txt.IndexOf("vide", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 txt.IndexOf("unused", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 txt.IndexOf("frei", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!empty && txt.Length > 0 && !Regex.IsMatch(txt, @"^savegame\s*\d+$", RegexOptions.IgnoreCase))
                    {
                        s.Occupied = true;
                        string cleaned = Regex.Replace(txt, @"^savegame\s*\d+\s*[-:()]*\s*", "", RegexOptions.IgnoreCase);
                        cleaned = Regex.Replace(cleaned, @"\s*\(\d+\)\s*$", "").Trim().TrimEnd(')');
                        if (cleaned.Length > 0) s.Name = cleaned;
                    }
                }
            }
        }

        string[] gridBlocks = savesHtml.Split(new string[] { "<div class=\"container-row grid-row\">" }, StringSplitOptions.None);
        for (int i = 1; i < gridBlocks.Length; i++)
        {
            ParseSlotBlock(gridBlocks[i], bySlot, baseUrl);
        }
        foreach (Match tr in Regex.Matches(savesHtml, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            ParseSlotBlock(tr.Groups[1].Value, bySlot, baseUrl);
        }

        return bySlot.Values.OrderBy(s => s.Slot).ToList();
    }

    private static void ParseSlotBlock(string block, Dictionary<int, ServerSlotInfo> bySlot, string baseUrl)
    {
        if (string.IsNullOrEmpty(block)) return;
        string slotCell = LabelCell(block, "Slot") ?? LabelCell(block, "Savegame");
        int slot = ParseSlotNumber(slotCell);
        if (slot <= 0)
        {
            Match m = Regex.Match(block, @"href\s*=\s*""(?:[^""]*/)?savegame(\d+)(?:\.zip)?(?:[?#][^""]*)?""", RegexOptions.IgnoreCase);
            if (m.Success) int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
        }
        if (slot <= 0)
        {
            Match m = Regex.Match(block, @"delete_(\d+)\s*=\s*true", RegexOptions.IgnoreCase);
            if (m.Success) int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
        }
        if (slot <= 0)
        {
            Match m = Regex.Match(block, @"(?:savegame_?index|slot)\s*=\s*(\d+)", RegexOptions.IgnoreCase);
            if (m.Success) int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
        }
        if (slot <= 0)
        {
            Match m = Regex.Match(StripTags(block), @"\bSavegame\s*(\d+)\b", RegexOptions.IgnoreCase);
            if (m.Success) int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
        }
        if (slot < 1 || slot > 20) return;

        ServerSlotInfo info = bySlot[slot];
        info.Known = true;
        string name = LabelCell(block, "Name") ?? LabelCell(block, "Savegame Name");
        if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(slotCell) && !Regex.IsMatch(slotCell.Trim(), @"^savegame\s*\d+$", RegexOptions.IgnoreCase))
        {
            string cleaned = Regex.Replace(slotCell, @"\s*\(\d+\)\s*$", "").Trim();
            if (cleaned.Length > 0) name = cleaned;
        }
        string map = LabelCell(block, "Map");
        string date = LabelCell(block, "Date") ?? LabelCell(block, "Last Saved") ?? LabelCell(block, "Saved");
        string size = LabelCell(block, "Size");
        if (!string.IsNullOrEmpty(name)) info.Name = name;
        if (!string.IsNullOrEmpty(map)) info.Map = map;
        if (!string.IsNullOrEmpty(date)) info.Date = date;

        string bestDl = null;
        foreach (Match am in Regex.Matches(block, @"<a\b([^>]*)href\s*=\s*""([^""]*)""([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            string rawHref = WebUtility.HtmlDecode(am.Groups[2].Value).Trim();
            if (rawHref.Length == 0) continue;
            if (rawHref.IndexOf("delete_", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (rawHref.IndexOf("savegames.html", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            string attrs = am.Groups[1].Value + " " + am.Groups[3].Value;
            bool isSaveLink = Regex.IsMatch(rawHref, @"^(?:.*/)?savegame\d+(?:\.zip)?(?:[?#].*)?$", RegexOptions.IgnoreCase);
            bool hasDlTitle = attrs.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasDlHref = rawHref.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isSaveLink)
            {
                bestDl = rawHref;
                break;
            }
            if ((hasDlTitle || hasDlHref) && bestDl == null)
            {
                bestDl = rawHref;
            }
        }
        if (bestDl != null) info.DownloadUrl = ResolveUrl(baseUrl + "savegames.html?lang=en", bestDl);

        if (bestDl != null || !string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(map) || !string.IsNullOrEmpty(size) ||
            block.IndexOf("delete", StringComparison.OrdinalIgnoreCase) >= 0 ||
            block.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            if (string.IsNullOrEmpty(name) ||
                (name.IndexOf("empty", StringComparison.OrdinalIgnoreCase) < 0 &&
                 name.IndexOf("unused", StringComparison.OrdinalIgnoreCase) < 0 &&
                 name.IndexOf("leer", StringComparison.OrdinalIgnoreCase) < 0))
            {
                info.Occupied = true;
            }
        }
    }

    private static string LabelCell(string block, string label)
    {
        Match m = Regex.Match(block, "title=\"([^\"]*)\">\\s*<div[^>]*><b>" + Regex.Escape(label) + "</b>", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            string v = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            if (v.Length > 0) return v;
        }
        Match m2 = Regex.Match(block, "<b>" + Regex.Escape(label) + "</b></div>\\s*<div[^>]*>(.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (m2.Success)
        {
            string v = StripTags(m2.Groups[1].Value);
            if (v.Length > 0) return v;
        }
        return null;
    }

    public static void StopServer(string baseUrl, Job job)
    {
        string indexUrl = baseUrl + "index.html?lang=en";
        string html = ServerPage.GetAuthPage(baseUrl, "index.html?lang=en");
        List<HtmlForm> forms = ParseForms(html, indexUrl);
        HtmlForm stopForm = null;
        HtmlControl stopBtn = null;
        foreach (HtmlForm f in forms)
        {
            HtmlControl b = f.FindSubmit(IsStopButton);
            if (b != null) { stopForm = f; stopBtn = b; break; }
        }
        if (stopForm == null) return;

        List<KeyValuePair<string, string>> fields = stopForm.HiddenFields();
        AddSubmit(fields, stopBtn);
        PostFormUrlEncoded(baseUrl, stopForm.Action, fields);

        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (job != null) job.ThrowIfCancelled();
            Thread.Sleep(1500);
            string checkHtml = ServerPage.GetAuthPage(baseUrl, "index.html?lang=en");
            bool stillOnline = false;
            foreach (HtmlForm f in ParseForms(checkHtml, indexUrl))
            {
                if (f.FindSubmit(IsStopButton) != null && f.FindSubmit(IsStartButton) == null)
                {
                    stillOnline = true;
                    break;
                }
            }
            if (!stillOnline) return;
        }
        throw new AppError("serverStopTimeout", null);
    }

    public static void WaitUntilOffline(string baseUrl, int timeoutSec)
    {
        string indexUrl = baseUrl + "index.html?lang=en";
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (true)
        {
            try
            {
                string checkHtml = ServerPage.GetAuthPage(baseUrl, "index.html?lang=en");
                bool stillOnline = false;
                foreach (HtmlForm f in ParseForms(checkHtml, indexUrl))
                {
                    if (f.FindSubmit(IsStopButton) != null && f.FindSubmit(IsStartButton) == null)
                    {
                        stillOnline = true;
                        break;
                    }
                }
                if (!stillOnline) return;
            }
            catch (Exception) { }
            if (DateTime.UtcNow >= deadline) return;
            Thread.Sleep(1500);
        }
    }

    private static int ProbeEmptyUrl(string baseUrl, string url)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            HttpWebRequest req = ServerPage.Request(url, 30000);
            try
            {
                using (HttpWebResponse res = (HttpWebResponse)req.GetResponse())
                {
                    if (res.StatusCode == HttpStatusCode.NotFound) return 1;
                    if (res.StatusCode != HttpStatusCode.OK) return 0;

                    bool isHtml = res.ContentType != null && res.ContentType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (isHtml)
                    {
                        string body = "";
                        using (StreamReader sr = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) body = sr.ReadToEnd();
                        if (attempt == 0 && ServerPage.HasLogin(baseUrl) && ServerPage.IsLoginPage(body) && ServerPage.DoLogin(baseUrl))
                            continue;
                        return 0;
                    }

                    if (res.ContentLength > 22)
                    {
                        req.Abort();
                        return 0;
                    }

                    byte[] buf = new byte[64];
                    int total = 0;
                    using (Stream input = res.GetResponseStream())
                    {
                        while (total < buf.Length)
                        {
                            int n = input.Read(buf, total, buf.Length - total);
                            if (n <= 0) break;
                            total += n;
                        }
                    }

                    // GIANTS Dedicated Server 10.0.0.0 returns HTTP 200 with an empty 22-byte ZIP EOCD record for empty slots.
                    if (total == 22 &&
                        buf[0] == 0x50 && buf[1] == 0x4B && buf[2] == 0x05 && buf[3] == 0x06 &&
                        (buf[10] | (buf[11] << 8)) == 0)
                        return 2;

                    return 0;
                }
            }
            catch (WebException ex)
            {
                HttpWebResponse errRes = ex.Response as HttpWebResponse;
                if (errRes != null)
                {
                    try
                    {
                        if (errRes.StatusCode == HttpStatusCode.NotFound) return 1;
                    }
                    finally { errRes.Close(); }
                }
                return 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }
        return 0;
    }

    public static bool ConfirmSavegameSlotEmpty(string baseUrl, int slot)
    {
        string slotStr = slot.ToString(CultureInfo.InvariantCulture);
        string primaryUrl = baseUrl + "savegame" + slotStr;
        int r1 = ProbeEmptyUrl(baseUrl, primaryUrl);
        if (r1 == 1 && ServerPage.HasLogin(baseUrl))
        {
            // GIANTS Dedicated Server 10.0.0.0 returns HTTP 404 for /savegame<N> when unauthenticated,
            // so re-authenticate before trusting a 404 as an empty slot.
            if (!ServerPage.DoLogin(baseUrl)) return false;
            r1 = ProbeEmptyUrl(baseUrl, primaryUrl);
        }
        if (r1 == 2) return true;
        if (r1 == 0) return false;
        int r2 = ProbeEmptyUrl(baseUrl, baseUrl + "savegames/savegame" + slotStr + ".zip");
        return r2 == 1 || r2 == 2;
    }

    public static void StartServer(string baseUrl, Job job)
    {
        string indexUrl = baseUrl + "index.html?lang=en";
        string html = ServerPage.GetAuthPage(baseUrl, "index.html?lang=en");
        List<HtmlForm> forms = ParseForms(html, indexUrl);
        HtmlForm startForm = null;
        HtmlControl startBtn = null;
        foreach (HtmlForm f in forms)
        {
            HtmlControl b = f.FindSubmit(IsStartButton);
            if (b != null) { startForm = f; startBtn = b; break; }
        }
        if (startForm == null)
        {
            foreach (HtmlForm f in forms)
            {
                if (f.FindSubmit(IsStopButton) != null) return;
            }
            throw new AppError("noControlRights", null);
        }

        List<KeyValuePair<string, string>> fields = CollectAllFormFields(startForm);
        AddSubmit(fields, startBtn);
        PostFormUrlEncoded(baseUrl, startForm.Action, fields);

        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (job != null) job.ThrowIfCancelled();
            Thread.Sleep(1500);
            string checkHtml = ServerPage.GetAuthPage(baseUrl, "index.html?lang=en");
            string err = ExtractResponseError(checkHtml);
            if (err != null) throw new AppError("serverActionFailed", err);
            foreach (HtmlForm f in ParseForms(checkHtml, indexUrl))
            {
                if (f.FindSubmit(IsStopButton) != null && f.FindSubmit(IsStartButton) == null) return;
            }
        }
    }

    private static List<KeyValuePair<string, string>> CollectAllFormFields(HtmlForm form)
    {
        List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
        foreach (HtmlControl c in form.Controls)
        {
            if (c.Disabled || string.IsNullOrEmpty(c.Name)) continue;
            if (c.Tag == "button") continue;
            if (c.Type == "submit" || c.Type == "button" || c.Type == "reset" || c.Type == "image" || c.Type == "file") continue;
            if (c.Type == "checkbox" || c.Type == "radio")
            {
                if (c.Checked) fields.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? "on"));
                continue;
            }
            fields.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? ""));
        }
        foreach (HtmlSelect sel in form.Selects)
        {
            if (sel.Disabled || string.IsNullOrEmpty(sel.Name)) continue;
            HtmlOption opt = sel.SelectedOption();
            if (opt != null) fields.Add(new KeyValuePair<string, string>(sel.Name, opt.Value ?? ""));
        }
        return fields;
    }

    public static void UploadMod(string baseUrl, string localZipPath, Action<long> progress, Func<bool> cancelled)
    {
        string modsUrl = baseUrl + "mods.html?lang=en";
        string html = ServerPage.GetAuthPage(baseUrl, "mods.html?lang=en");
        List<HtmlForm> forms = ParseForms(html, modsUrl);
        HtmlForm uploadForm = null;
        HtmlControl fileInput = null;
        foreach (HtmlForm f in forms)
        {
            HtmlControl fi = f.FindFileInput("modUpload");
            if (fi != null) { uploadForm = f; fileInput = fi; break; }
        }
        if (uploadForm == null)
        {
            foreach (HtmlForm f in forms)
            {
                HtmlControl fi = f.FindFileInput(null);
                if (fi != null) { uploadForm = f; fileInput = fi; break; }
            }
        }
        if (uploadForm == null || fileInput == null) throw new AppError("noModRights", null);

        List<KeyValuePair<string, string>> fields = uploadForm.HiddenFields();
        HtmlControl submit = uploadForm.FindSubmit(c => ControlLabelContains(c, "upload")) ?? uploadForm.FindSubmit(c => true);
        AddSubmit(fields, submit);
        PostFormMultipart(baseUrl, uploadForm.Action, fields, fileInput.Name ?? "modUpload", localZipPath, Path.GetFileName(localZipPath), progress, cancelled);
    }

    private static string ResolveCheckboxModName(HtmlForm form, HtmlControl cb, List<ServerMod> serverMods, List<ServerMod> serverDlcs)
    {
        string val = (cb.Value ?? "").Trim();
        if (val.Length > 0 && !Regex.IsMatch(val, @"^\d+$"))
        {
            string stripped = val.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || val.EndsWith(".dlc", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(val)
                : val;
            if (stripped.Length > 0) return stripped;
        }

        if (Regex.IsMatch(val, @"^\d+$"))
        {
            int idx;
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
            {
                if (serverMods != null)
                {
                    foreach (ServerMod m in serverMods)
                    {
                        if (m.Index == idx) return m.ModName;
                    }
                }
                if (serverDlcs != null)
                {
                    foreach (ServerMod d in serverDlcs)
                    {
                        if (d.Index == idx) return d.ModName;
                    }
                }
            }
        }

        string row = SurroundingRow(form.RawHtml, cb.Pos);
        if (!string.IsNullOrEmpty(row))
        {
            Match dl = Regex.Match(row, @"href=""mods/([^""]+)\.zip""", RegexOptions.IgnoreCase);
            if (dl.Success) return Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(WebUtility.HtmlDecode(dl.Groups[1].Value)));

            Match fn = Regex.Match(row, @"title=""([^""]+)"">\s*<div[^>]*><b>Filename</b>", RegexOptions.IgnoreCase);
            if (fn.Success)
            {
                string file = WebUtility.HtmlDecode(fn.Groups[1].Value).Trim();
                if (file.Length > 0) return Path.GetFileNameWithoutExtension(file);
            }

            Match mi = Regex.Match(row, @"mod_index=(\d+)", RegexOptions.IgnoreCase);
            if (mi.Success)
            {
                int idx;
                if (int.TryParse(mi.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                {
                    if (serverMods != null)
                    {
                        foreach (ServerMod m in serverMods)
                        {
                            if (m.Index == idx) return m.ModName;
                        }
                    }
                    if (serverDlcs != null)
                    {
                        foreach (ServerMod d in serverDlcs)
                        {
                            if (d.Index == idx) return d.ModName;
                        }
                    }
                }
            }

            if (serverDlcs != null)
            {
                foreach (ServerMod d in serverDlcs)
                {
                    string norm = ServerPage.NormalizeDlcName(d.ModName);
                    if (!string.IsNullOrEmpty(d.FileName) && row.IndexOf(d.FileName, StringComparison.OrdinalIgnoreCase) >= 0) return d.ModName;
                    if (!string.IsNullOrEmpty(d.ModName) && row.IndexOf(d.ModName, StringComparison.OrdinalIgnoreCase) >= 0) return d.ModName;
                    if (norm.Length > 0 && row.IndexOf("pdlc_" + norm, StringComparison.OrdinalIgnoreCase) >= 0) return d.ModName;
                    if (norm.Length > 0 && row.IndexOf(norm, StringComparison.OrdinalIgnoreCase) >= 0) return d.ModName;
                    if (!string.IsNullOrEmpty(d.Title) && row.IndexOf(d.Title, StringComparison.OrdinalIgnoreCase) >= 0) return d.ModName;
                }
            }
            if (serverMods != null)
            {
                foreach (ServerMod m in serverMods)
                {
                    if (!string.IsNullOrEmpty(m.FileName) && row.IndexOf(m.FileName, StringComparison.OrdinalIgnoreCase) >= 0) return m.ModName;
                    if (!string.IsNullOrEmpty(m.ModName) && row.IndexOf(m.ModName, StringComparison.OrdinalIgnoreCase) >= 0) return m.ModName;
                }
            }
        }

        return null;
    }

    private static bool MatchesWanted(string resolvedName, HashSet<string> wantedExact, HashSet<string> wantedDlcNorm)
    {
        if (string.IsNullOrEmpty(resolvedName)) return false;
        if (wantedExact != null && wantedExact.Contains(resolvedName)) return true;
        if (wantedDlcNorm != null && wantedDlcNorm.Count > 0)
        {
            string norm = ServerPage.NormalizeDlcName(resolvedName);
            if (norm.Length > 0 && wantedDlcNorm.Contains(norm)) return true;
        }
        return false;
    }

    private static string SurroundingRow(string html, int pos)
    {
        if (string.IsNullOrEmpty(html) || pos < 0 || pos >= html.Length) return null;
        int startTr = html.LastIndexOf("<tr", pos, StringComparison.OrdinalIgnoreCase);
        int startDiv = html.LastIndexOf("<div class=\"container-row", pos, StringComparison.OrdinalIgnoreCase);
        int start = Math.Max(startTr, startDiv);
        if (start < 0) start = Math.Max(0, pos - 400);
        int end = -1;
        if (start == startTr && startTr >= 0) end = html.IndexOf("</tr>", pos, StringComparison.OrdinalIgnoreCase);
        else
        {
            int nextDiv = html.IndexOf("<div class=\"container-row", pos + 1, StringComparison.OrdinalIgnoreCase);
            if (nextDiv > pos) end = nextDiv;
        }
        if (end < 0) end = Math.Min(html.Length, pos + 600);
        return html.Substring(start, end - start);
    }

    public static void DeleteMods(string baseUrl, HashSet<string> modNamesToDelete, List<ServerMod> serverMods, Job job)
    {
        if (modNamesToDelete == null || modNamesToDelete.Count == 0) return;
        string modsUrl = baseUrl + "mods.html?lang=en";
        string html = ServerPage.GetAuthPage(baseUrl, "mods.html?lang=en");
        List<HtmlForm> forms = ParseForms(html, modsUrl);

        HtmlForm bulkForm = null;
        HtmlControl deleteBtn = null;
        foreach (HtmlForm f in forms)
        {
            HtmlControl b = f.FindSubmit(c => ControlLabelContains(c, "delete") || ControlLabelContains(c, "remove"));
            if (b != null && f.Checkboxes().Count > 0)
            {
                bulkForm = f;
                deleteBtn = b;
                break;
            }
        }

        if (bulkForm != null)
        {
            List<KeyValuePair<string, string>> fields = bulkForm.HiddenFields();
            int matched = 0;
            foreach (HtmlControl cb in bulkForm.Checkboxes())
            {
                string modName = ResolveCheckboxModName(bulkForm, cb, serverMods, null);
                if (modName != null && modNamesToDelete.Contains(modName))
                {
                    fields.Add(new KeyValuePair<string, string>(cb.Name, cb.Value ?? "on"));
                    matched++;
                }
            }
            if (matched > 0)
            {
                AddSubmit(fields, deleteBtn);
                PostFormUrlEncoded(baseUrl, bulkForm.Action, fields);
            }
            return;
        }

        // Fallback: per-row delete submit buttons inside one or more forms (e.g. GIANTS 10.0.0.0 <button type="submit" name="deleteinactive" value="ModName.zip">)
        HashSet<string> remaining = new HashSet<string>(modNamesToDelete, StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            if (job != null) job.ThrowIfCancelled();
            html = ServerPage.GetAuthPage(baseUrl, "mods.html?lang=en");
            forms = ParseForms(html, modsUrl);
            bool deletedAny = false;
            foreach (HtmlForm f in forms)
            {
                // First check per-row submit buttons carrying the mod filename/name/index in value (GIANTS 10.0.0.0)
                HtmlControl rowBtn = null;
                string rowModName = null;
                foreach (HtmlControl c in f.Controls)
                {
                    bool isSubmit = (c.Tag == "input" && (c.Type == "submit" || c.Type == "image")) ||
                                    (c.Tag == "button" && (string.IsNullOrEmpty(c.Type) || c.Type == "submit"));
                    if (!isSubmit || c.Disabled || string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Value)) continue;
                    string nm = c.Name.ToLowerInvariant();
                    if (nm.IndexOf("delete", StringComparison.Ordinal) < 0 && nm.IndexOf("remove", StringComparison.Ordinal) < 0) continue;
                    string val = c.Value.Trim();
                    string stripped = val.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(val) : val;
                    if (remaining.Contains(stripped))
                    {
                        rowBtn = c;
                        rowModName = stripped;
                        break;
                    }
                    if (Regex.IsMatch(val, @"^\d+$") && serverMods != null)
                    {
                        int idx;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                        {
                            ServerMod sm = serverMods.FirstOrDefault(m => m.Index == idx);
                            if (sm != null && remaining.Contains(sm.ModName))
                            {
                                rowBtn = c;
                                rowModName = sm.ModName;
                                break;
                            }
                        }
                    }
                }
                if (rowBtn != null && rowModName != null)
                {
                    List<KeyValuePair<string, string>> btnFields = f.HiddenFields();
                    AddSubmit(btnFields, rowBtn);
                    PostFormUrlEncoded(baseUrl, f.Action, btnFields);
                    remaining.Remove(rowModName);
                    deletedAny = true;
                    break;
                }

                // Otherwise check per-row separate forms with hidden fields
                HtmlControl b = f.FindSubmit(c => ControlLabelContains(c, "delete") || ControlLabelContains(c, "remove"));
                if (b == null) continue;
                List<KeyValuePair<string, string>> fields = f.HiddenFields();
                string foundName = null;
                foreach (KeyValuePair<string, string> kv in fields)
                {
                    string stripped = kv.Value.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(kv.Value) : kv.Value;
                    if (remaining.Contains(stripped)) { foundName = stripped; break; }
                    if (Regex.IsMatch(kv.Value, @"^\d+$") && serverMods != null)
                    {
                        int idx;
                        if (int.TryParse(kv.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                        {
                            ServerMod sm = serverMods.FirstOrDefault(m => m.Index == idx);
                            if (sm != null && remaining.Contains(sm.ModName)) { foundName = sm.ModName; break; }
                        }
                    }
                }
                if (foundName == null) continue;
                AddSubmit(fields, b);
                PostFormUrlEncoded(baseUrl, f.Action, fields);
                remaining.Remove(foundName);
                deletedAny = true;
                break;
            }
            if (!deletedAny) break;
        }
    }

    public static void DownloadAuthFile(string baseUrl, string url, string destPath, string errorCode, string errorLabel, Action<long> onBytes, Func<bool> cancelled)
    {
        string part = destPath + ".part";
        try { if (File.Exists(part)) File.Delete(part); } catch (Exception) { }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            HttpWebRequest req = ServerPage.Request(url, 60000);
            try
            {
                using (HttpWebResponse res = (HttpWebResponse)req.GetResponse())
                {
                    if ((int)res.StatusCode < 200 || (int)res.StatusCode >= 300)
                        throw new AppError(errorCode, errorLabel);
                    bool isHtml = res.ContentType != null && res.ContentType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (isHtml)
                    {
                        string body = "";
                        using (StreamReader sr = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) body = sr.ReadToEnd();
                        if (attempt == 0 && ServerPage.HasLogin(baseUrl) && ServerPage.IsLoginPage(body) && ServerPage.DoLogin(baseUrl))
                            continue;
                        throw new AppError(errorCode, errorLabel);
                    }

                    string dir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    using (Stream input = res.GetResponseStream())
                    using (FileStream output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                    {
                        byte[] buffer = new byte[1 << 16];
                        bool checkedPrefix = false;
                        long total = 0;
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (cancelled != null && cancelled()) { req.Abort(); throw new AppError("cancelled", null); }
                            if (!checkedPrefix)
                            {
                                int checkLen = Math.Min(read, 32);
                                string head = Encoding.ASCII.GetString(buffer, 0, checkLen).TrimStart();
                                if (head.StartsWith("<", StringComparison.Ordinal) ||
                                    head.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                                    head.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
                                {
                                    checkedPrefix = true;
                                    output.Dispose();
                                    try { if (File.Exists(part)) File.Delete(part); } catch (Exception) { }
                                    if (attempt == 0 && ServerPage.HasLogin(baseUrl) && ServerPage.DoLogin(baseUrl))
                                        goto retryLogin;
                                    throw new AppError(errorCode, errorLabel);
                                }
                                checkedPrefix = true;
                            }
                            output.Write(buffer, 0, read);
                            total += read;
                            if (onBytes != null) onBytes(read);
                        }
                        if (total <= 0)
                            throw new AppError(errorCode, errorLabel);
                    }
                    if (File.Exists(destPath)) File.Delete(destPath);
                    File.Move(part, destPath);
                    return;
                }
            }
            catch (AppError)
            {
                try { if (File.Exists(part)) File.Delete(part); } catch (Exception) { }
                throw;
            }
            catch (WebException ex)
            {
                try { if (File.Exists(part)) File.Delete(part); } catch (Exception) { }
                throw new AppError(errorCode, errorLabel + ": " + ex.Message);
            }
            catch (Exception)
            {
                try { if (File.Exists(part)) File.Delete(part); } catch (Exception) { }
                throw;
            }
        retryLogin:
            continue;
        }
        throw new AppError(errorCode, errorLabel);
    }

    public static void DownloadSavegameBackup(string baseUrl, int slot, string downloadUrl, string destZip, Action<long> onBytes, Func<bool> cancelled)
    {
        string slotStr = slot.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(downloadUrl))
        {
            DownloadAuthFile(baseUrl, downloadUrl, destZip, "backupSavegameFailed", "Savegame " + slotStr, onBytes, cancelled);
            return;
        }
        string primaryUrl = baseUrl + "savegame" + slotStr;
        try
        {
            DownloadAuthFile(baseUrl, primaryUrl, destZip, "backupSavegameFailed", "Savegame " + slotStr, onBytes, cancelled);
        }
        catch (AppError ex)
        {
            if (ex.Arg != null && ex.Arg.IndexOf("404", StringComparison.Ordinal) >= 0)
            {
                string fallbackUrl = baseUrl + "savegames/savegame" + slotStr + ".zip";
                DownloadAuthFile(baseUrl, fallbackUrl, destZip, "backupSavegameFailed", "Savegame " + slotStr, onBytes, cancelled);
                return;
            }
            throw;
        }
    }

    public static void UploadSavegame(string baseUrl, int targetSlot, string savegameName, string zipPath, Action<long> progress, Func<bool> cancelled)
    {
        string savesUrl = baseUrl + "savegames.html?lang=en";
        string html = ServerPage.GetAuthPage(baseUrl, "savegames.html?lang=en");
        List<HtmlForm> forms = ParseForms(html, savesUrl);
        HtmlForm uploadForm = null;
        HtmlControl fileInput = null;
        foreach (HtmlForm f in forms)
        {
            HtmlControl fi = f.FindFileInput(null);
            if (fi != null) { uploadForm = f; fileInput = fi; break; }
        }
        if (uploadForm == null || fileInput == null) throw new AppError("noSavegameRights", null);

        List<KeyValuePair<string, string>> fields = uploadForm.HiddenFields();
        string slotStr = targetSlot.ToString(CultureInfo.InvariantCulture);

        foreach (HtmlSelect sel in uploadForm.Selects)
        {
            if (sel.Disabled || string.IsNullOrEmpty(sel.Name)) continue;
            if (IsSavegameSlotSelect(sel))
            {
                string chosen = slotStr;
                foreach (HtmlOption o in sel.Options)
                {
                    if (string.Equals(o.Value, slotStr, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(o.Value, "savegame" + slotStr, StringComparison.OrdinalIgnoreCase) ||
                        ParseSlotNumber(o.Value) == targetSlot ||
                        ParseSlotNumber(o.Text) == targetSlot)
                    {
                        chosen = o.Value;
                        break;
                    }
                }
                fields.Add(new KeyValuePair<string, string>(sel.Name, chosen));
            }
            else
            {
                HtmlOption opt = sel.SelectedOption();
                if (opt != null) fields.Add(new KeyValuePair<string, string>(sel.Name, opt.Value ?? ""));
            }
        }

        foreach (HtmlControl c in uploadForm.Controls)
        {
            if (c.Disabled || c.Tag != "input" || c.Type != "text" || string.IsNullOrEmpty(c.Name)) continue;
            if (c.Name.IndexOf("name", StringComparison.OrdinalIgnoreCase) >= 0)
                fields.Add(new KeyValuePair<string, string>(c.Name, savegameName ?? ("Savegame " + slotStr)));
            else
                fields.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? ""));
        }

        HtmlControl submit = uploadForm.FindSubmit(c => ControlLabelContains(c, "upload")) ?? uploadForm.FindSubmit(c => true);
        AddSubmit(fields, submit);
        PostFormMultipart(baseUrl, uploadForm.Action, fields, fileInput.Name ?? "savegame", zipPath, "savegame" + slotStr + ".zip", progress, cancelled);
    }

    public static void SelectSavegameSlot(string baseUrl, int targetSlot)
    {
        string indexUrl = baseUrl + "index.html?lang=en";
        string html = ServerPage.GetAuthPage(baseUrl, "index.html?lang=en");
        List<HtmlForm> forms = ParseForms(html, indexUrl);
        HtmlForm configForm = null;
        HtmlSelect slotSelect = null;
        foreach (HtmlForm f in forms)
        {
            foreach (HtmlSelect sel in f.Selects)
            {
                if (IsSavegameSlotSelect(sel))
                {
                    configForm = f;
                    slotSelect = sel;
                    break;
                }
            }
            if (configForm != null) break;
        }
        if (configForm == null || slotSelect == null) throw new AppError("noControlRights", null);

        string slotStr = targetSlot.ToString(CultureInfo.InvariantCulture);
        string chosen = slotStr;
        foreach (HtmlOption o in slotSelect.Options)
        {
            if (string.Equals(o.Value, slotStr, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.Value, "savegame" + slotStr, StringComparison.OrdinalIgnoreCase) ||
                ParseSlotNumber(o.Value) == targetSlot ||
                ParseSlotNumber(o.Text) == targetSlot)
            {
                chosen = o.Value;
                break;
            }
        }

        List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
        foreach (HtmlControl c in configForm.Controls)
        {
            if (c.Disabled || string.IsNullOrEmpty(c.Name) || c.Tag == "button") continue;
            if (c.Type == "submit" || c.Type == "button" || c.Type == "reset" || c.Type == "image" || c.Type == "file") continue;
            if (c.Type == "checkbox" || c.Type == "radio")
            {
                if (c.Checked) fields.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? "on"));
                continue;
            }
            fields.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? ""));
        }
        foreach (HtmlSelect sel in configForm.Selects)
        {
            if (sel.Disabled || string.IsNullOrEmpty(sel.Name)) continue;
            if (sel == slotSelect)
                fields.Add(new KeyValuePair<string, string>(sel.Name, chosen));
            else
            {
                HtmlOption opt = sel.SelectedOption();
                if (opt != null) fields.Add(new KeyValuePair<string, string>(sel.Name, opt.Value ?? ""));
            }
        }

        HtmlControl saveBtn = configForm.FindSubmit(c => ControlLabelContains(c, "save")) ??
                              configForm.FindSubmit(c => !IsStartButton(c) && !IsStopButton(c) && !ControlLabelContains(c, "activate") && !ControlLabelContains(c, "deactivate"));
        if (saveBtn == null) throw new AppError("noControlRights", null);
        AddSubmit(fields, saveBtn);
        PostFormUrlEncoded(baseUrl, configForm.Action, fields);
    }

    public static void DeactivateMods(string baseUrl, HashSet<string> modNamesToDeactivate, Job job)
    {
        if (modNamesToDeactivate == null || modNamesToDeactivate.Count == 0) return;
        bool canManage;
        List<ServerMod> serverDlcs;
        List<ServerMod> serverMods = ServerPage.FetchAllowEmpty(baseUrl, out canManage, out serverDlcs);

        string pageRel = "index.html?lang=en";
        string pageUrl = baseUrl + pageRel;
        string html = ServerPage.GetAuthPage(baseUrl, pageRel);
        List<HtmlForm> forms = ParseForms(html, pageUrl);
        HtmlForm deactForm = FindDeactivateForm(forms);
        if (deactForm == null)
        {
            pageRel = "mods.html?lang=en";
            pageUrl = baseUrl + pageRel;
            html = ServerPage.GetAuthPage(baseUrl, pageRel);
            forms = ParseForms(html, pageUrl);
            deactForm = FindDeactivateForm(forms);
        }
        if (deactForm == null) return;

        HtmlControl deactBtn = deactForm.FindSubmit(c => ControlLabelContains(c, "deactivate"));
        List<KeyValuePair<string, string>> fields = deactForm.HiddenFields();
        int matched = 0;
        foreach (HtmlControl cb in deactForm.Checkboxes())
        {
            string modName = ResolveCheckboxModName(deactForm, cb, serverMods, serverDlcs);
            if (modName != null && modNamesToDeactivate.Contains(modName))
            {
                fields.Add(new KeyValuePair<string, string>(cb.Name, cb.Value ?? "on"));
                matched++;
            }
        }
        if (matched > 0)
        {
            if (job != null) job.ThrowIfCancelled();
            AddSubmit(fields, deactBtn);
            PostFormUrlEncoded(baseUrl, deactForm.Action, fields);
        }
    }

    public static void SyncActiveMods(string baseUrl, HashSet<string> wantedModNames, HashSet<string> wantedDlcNames, Job job)
    {
        bool canManage;
        List<ServerMod> serverDlcs;
        List<ServerMod> serverMods = ServerPage.FetchAllowEmpty(baseUrl, out canManage, out serverDlcs);

        HashSet<string> wantedExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> wantedDlcNorm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (wantedModNames != null)
        {
            foreach (string m in wantedModNames)
            {
                if (!string.IsNullOrEmpty(m)) wantedExact.Add(m);
            }
        }
        if (wantedDlcNames != null)
        {
            foreach (string d in wantedDlcNames)
            {
                if (string.IsNullOrEmpty(d)) continue;
                wantedExact.Add(d);
                string norm = ServerPage.NormalizeDlcName(d);
                if (norm.Length > 0)
                {
                    wantedDlcNorm.Add(norm);
                    wantedExact.Add(norm);
                    wantedExact.Add("pdlc_" + norm);
                }
            }
        }
        if (serverDlcs != null && wantedDlcNorm.Count > 0)
        {
            foreach (ServerMod sd in serverDlcs)
            {
                string snorm = ServerPage.NormalizeDlcName(sd.ModName);
                if (snorm.Length > 0 && wantedDlcNorm.Contains(snorm))
                {
                    if (!string.IsNullOrEmpty(sd.ModName)) wantedExact.Add(sd.ModName);
                    if (!string.IsNullOrEmpty(sd.FileName)) wantedExact.Add(Path.GetFileNameWithoutExtension(sd.FileName));
                }
            }
        }

        string pageRel = "index.html?lang=en";
        string pageUrl = baseUrl + pageRel;
        string html = ServerPage.GetAuthPage(baseUrl, pageRel);
        List<HtmlForm> forms = ParseForms(html, pageUrl);

        List<HtmlForm> deactForms = FindDeactivateForms(forms);
        List<HtmlForm> actForms = FindActivateForms(forms);
        if (deactForms.Count == 0 && actForms.Count == 0)
        {
            pageRel = "mods.html?lang=en";
            pageUrl = baseUrl + pageRel;
            html = ServerPage.GetAuthPage(baseUrl, pageRel);
            forms = ParseForms(html, pageUrl);
            deactForms = FindDeactivateForms(forms);
            actForms = FindActivateForms(forms);
        }

        // Pass 1: Deactivate anything active that is NOT wanted (across ALL deactivate forms)
        List<string> deactivated = new List<string>();
        HashSet<string> deactAttempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            if (deactAttempted.Count > 0)
            {
                html = ServerPage.GetAuthPage(baseUrl, pageRel);
                forms = ParseForms(html, pageUrl);
                deactForms = FindDeactivateForms(forms);
            }
            bool postedAny = false;
            foreach (HtmlForm deactForm in deactForms)
            {
                HtmlControl deactBtn = deactForm.FindSubmit(c => ControlLabelContains(c, "deactivate"));
                List<KeyValuePair<string, string>> fields = deactForm.HiddenFields();
                List<string> batch = new List<string>();
                foreach (HtmlControl cb in deactForm.Checkboxes())
                {
                    string modName = ResolveCheckboxModName(deactForm, cb, serverMods, serverDlcs);
                    if (modName != null && !MatchesWanted(modName, wantedExact, wantedDlcNorm) && !deactAttempted.Contains(modName))
                    {
                        fields.Add(new KeyValuePair<string, string>(cb.Name, cb.Value ?? "on"));
                        batch.Add(modName);
                    }
                }
                if (batch.Count == 0) continue;
                foreach (string name in batch) deactAttempted.Add(name);
                if (job != null) job.ThrowIfCancelled();
                AddSubmit(fields, deactBtn);
                PostFormUrlEncoded(baseUrl, deactForm.Action, fields);
                deactivated.AddRange(batch);
                postedAny = true;
                break;
            }
            if (!postedAny) break;
        }
        if (deactivated.Count > 0) AppEnv.Log("PushDeactivate", string.Join(", ", deactivated.ToArray()));

        // Pass 2: Re-fetch page and activate everything available that IS wanted (across ALL activate forms)
        html = ServerPage.GetAuthPage(baseUrl, pageRel);
        forms = ParseForms(html, pageUrl);
        actForms = FindActivateForms(forms);
        if (actForms.Count > 0)
        {
            List<string> activated = new List<string>();
            HashSet<string> actAttempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                if (actAttempted.Count > 0)
                {
                    html = ServerPage.GetAuthPage(baseUrl, pageRel);
                    forms = ParseForms(html, pageUrl);
                    actForms = FindActivateForms(forms);
                }
                bool postedAny = false;
                foreach (HtmlForm actForm in actForms)
                {
                    HtmlControl actBtn = actForm.FindSubmit(c => ControlLabelContains(c, "activate") && !ControlLabelContains(c, "deactivate"));
                    List<KeyValuePair<string, string>> fields = actForm.HiddenFields();
                    List<string> batch = new List<string>();
                    foreach (HtmlControl cb in actForm.Checkboxes())
                    {
                        string modName = ResolveCheckboxModName(actForm, cb, serverMods, serverDlcs);
                        if (modName != null && MatchesWanted(modName, wantedExact, wantedDlcNorm) && !actAttempted.Contains(modName))
                        {
                            fields.Add(new KeyValuePair<string, string>(cb.Name, cb.Value ?? "on"));
                            batch.Add(modName);
                        }
                    }
                    if (batch.Count == 0) continue;
                    foreach (string name in batch) actAttempted.Add(name);
                    if (job != null) job.ThrowIfCancelled();
                    AddSubmit(fields, actBtn);
                    PostFormUrlEncoded(baseUrl, actForm.Action, fields);
                    activated.AddRange(batch);
                    postedAny = true;
                    break;
                }
                if (!postedAny) break;
            }
            if (activated.Count > 0) AppEnv.Log("PushActivate", string.Join(", ", activated.ToArray()));
            return;
        }

        // Single-form fallback (only if neither separate activate/deactivate form existed)
        if (deactAttempted.Count == 0 && deactForms.Count == 0)
        {
            foreach (HtmlForm f in forms)
            {
                HtmlControl saveBtn = f.FindSubmit(c => ControlLabelContains(c, "save") || ControlLabelContains(c, "apply"));
                if (saveBtn == null || f.Checkboxes().Count == 0) continue;
                bool anyMod = false;
                List<KeyValuePair<string, string>> fields = f.HiddenFields();
                List<string> activated = new List<string>();
                foreach (HtmlControl cb in f.Checkboxes())
                {
                    string modName = ResolveCheckboxModName(f, cb, serverMods, serverDlcs);
                    if (modName == null) continue;
                    anyMod = true;
                    if (MatchesWanted(modName, wantedExact, wantedDlcNorm))
                    {
                        fields.Add(new KeyValuePair<string, string>(cb.Name, cb.Value ?? "on"));
                        activated.Add(modName);
                    }
                }
                if (anyMod)
                {
                    if (job != null) job.ThrowIfCancelled();
                    AddSubmit(fields, saveBtn);
                    PostFormUrlEncoded(baseUrl, f.Action, fields);
                    if (activated.Count > 0) AppEnv.Log("PushActivate", string.Join(", ", activated.ToArray()));
                    return;
                }
            }
        }
    }

    private static List<HtmlForm> FindDeactivateForms(List<HtmlForm> forms)
    {
        List<HtmlForm> list = new List<HtmlForm>();
        foreach (HtmlForm f in forms)
        {
            HtmlControl b = f.FindSubmit(c => ControlLabelContains(c, "deactivate"));
            if (b != null && f.Checkboxes().Count > 0) list.Add(f);
        }
        return list;
    }

    private static List<HtmlForm> FindActivateForms(List<HtmlForm> forms)
    {
        List<HtmlForm> list = new List<HtmlForm>();
        foreach (HtmlForm f in forms)
        {
            HtmlControl b = f.FindSubmit(c => ControlLabelContains(c, "activate") && !ControlLabelContains(c, "deactivate"));
            if (b != null && f.Checkboxes().Count > 0) list.Add(f);
        }
        return list;
    }

    private static HtmlForm FindDeactivateForm(List<HtmlForm> forms)
    {
        List<HtmlForm> list = FindDeactivateForms(forms);
        return list.Count > 0 ? list[0] : null;
    }

    private static HtmlForm FindActivateForm(List<HtmlForm> forms)
    {
        List<HtmlForm> list = FindActivateForms(forms);
        return list.Count > 0 ? list[0] : null;
    }
}
