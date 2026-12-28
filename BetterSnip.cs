// BetterSnip: press a key, crop, draw on it in red, press the key again, paste it anywhere.
// Crop with the right button instead and it records a video.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("BetterSnip")]
[assembly: AssemblyProduct("BetterSnip")]
[assembly: AssemblyVersion("1.0.0.0")]

static class Program
{
    [STAThread]
    static void Main()
    {
        bool first, isNew;
        using (var mutex = new Mutex(true, "BetterSnip.Running", out first))
        using (var snip = new EventWaitHandle(false, EventResetMode.AutoReset, "BetterSnip.Snip", out isNew))
        {
            // Opening the exe while it is already running just takes a snip.
            if (!first) { snip.Set(); return; }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var app = new App(snip)) Application.Run(app);
        }
    }
}

class App : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string KeyFile = Path.Combine(Application.StartupPath, "bettersnip-key.txt");

    readonly Control ui = new Control();   // used to get from the hook back onto the message loop
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ToolStripMenuItem snipItem, keyItem, startupItem;
    readonly KeyboardHook hook;
    readonly RegisteredWaitHandle waiter;
    Keys key = Keys.PrintScreen;
    Overlay overlay;
    KeyPicker picker;
    Recorder recorder;
    System.Windows.Forms.Timer pasteTimer;
    Notice notice;
    string lastLink;   // the latest Catbox upload

    public App(EventWaitHandle snip)
    {
        ui.CreateControl();
        IntPtr forceHandle = ui.Handle;
        LoadKey();

        snipItem = new ToolStripMenuItem("", null, delegate { Open(); });
        keyItem = new ToolStripMenuItem("Change key...", null, delegate { PickKey(); });
        startupItem = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
        var linkItem = new ToolStripMenuItem("Open last Catbox link", null, delegate { OpenLink(lastLink); });
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[] { snipItem, linkItem, keyItem, startupItem, new ToolStripSeparator(),
            new ToolStripMenuItem("Quit", null, delegate { ExitThread(); }) });
        menu.Opening += delegate { startupItem.Checked = StartsWithWindows(); linkItem.Enabled = lastLink != null; };

        tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Open(); };
        ShowKey();
        tray.Visible = true;

        hook = new KeyboardHook(OnKey);
        waiter = ThreadPool.RegisterWaitForSingleObject(snip, delegate { Later(Open); }, null, -1, false);
        string tip = "Press " + KeyName(key) + " to grab your screen.";
        if (TakePrintScreen()) tip += " Windows' own Print Screen shortcut for Snipping Tool is now off.";
        Say(3000, "BetterSnip is running", tip, ToolTipIcon.None);
    }

    // Our own message instead of a Windows notification, because those are often turned off.
    // Zero milliseconds means it stays until the next message.
    void Say(int ms, string title, string text, ToolTipIcon icon, string link = null)
    {
        if (notice != null) notice.Dispose();
        notice = new Notice(Screen.FromPoint(Cursor.Position), ms, title, text, icon, link != null);
        notice.OpenClicked += delegate { OpenLink(link); };
        notice.Show();
    }

    void OpenLink(string link)
    {
        try { Process.Start(link); }
        catch (Exception e) { Say(5000, "Couldn't open the link", e.Message, ToolTipIcon.Error); }
    }

    void Later(Action a)
    {
        try { ui.BeginInvoke(a); } catch (InvalidOperationException) { }   // shutting down
    }

    // Runs inside the keyboard hook, so it only decides and queues. True means "swallow this key".
    bool OnKey(Keys k, bool ctrl, bool otherModifier)
    {
        if (picker != null)
        {
            if (KeyPicker.IsModifier(k)) return false;
            Later(() => { if (picker != null) picker.Offer(k); });
            return true;
        }
        if (k == key && !ctrl && !otherModifier)
        {
            Later(() => { if (overlay == null) Open(); else overlay.Finish(true); });   // Open also ends a recording
            return true;
        }
        if (overlay == null || otherModifier) return false;
        if (k == Keys.Escape && !ctrl) Later(() => { if (overlay != null) overlay.Finish(false); });
        else if ((k == Keys.Enter && !ctrl) || (k == Keys.C && ctrl)) Later(() => { if (overlay != null) overlay.Finish(true); });
        else if (k == Keys.Z && ctrl) Later(() => { if (overlay != null) overlay.Undo(); });
        else return false;
        return true;
    }

    void Open()
    {
        if (recorder != null) { recorder.Stop(true); return; }
        if (overlay != null || picker != null) return;
        try { overlay = new Overlay(Screen.FromPoint(Cursor.Position).Bounds); }
        catch (Exception e)   // e.g. the lock screen or a UAC prompt is up
        {
            Say(4000, "Couldn't grab the screen", e.Message, ToolTipIcon.Error);
            return;
        }
        overlay.FormClosed += delegate { overlay.Dispose(); overlay = null; };
        overlay.CopyFailed += delegate
        {
            Say(4000, "Couldn't copy", "Another app is using the clipboard. Try again.", ToolTipIcon.Error);
        };
        overlay.ImgurClicked += picture => TryImgur(new Upload(picture));
        overlay.CatboxClicked += picture => TryCatbox(new Upload(picture));
        overlay.RecordClicked += Record;
        overlay.Show();
        overlay.Activate();
    }

    void Record(Rectangle area, Rectangle screen)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BetterSnip");
        recorder = new Recorder(area, screen, folder);
        recorder.Finished += (path, error) => Later(() => RecordingDone(path, error, recorder.Upload));
        recorder.Start();
    }

    void RecordingDone(string path, Exception error, bool upload)
    {
        recorder = null;
        if (error != null) Say(5000, "Couldn't record the screen", error.Message, ToolTipIcon.Error);
        if (path == null) return;
        string saved = "Saved as " + Path.GetFileName(path) + " in Videos\\BetterSnip.";
        bool copied = TryCopy(new DataObject(DataFormats.FileDrop, new[] { path }));
        if (upload) TryCatbox(new Upload(path));
        else if (copied) Say(4000, "Video copied, ready to paste", saved, ToolTipIcon.None);
        else Say(5000, "Video saved, but not copied", saved, ToolTipIcon.Warning);
    }

    static bool TryCopy(DataObject data)
    {
        try { Clipboard.SetDataObject(data, true, 10, 50); return true; }
        catch (ExternalException) { return false; }
    }

    // One picture or video on its way online. If one site fails the other gets a go, once: FirstProblem
    // is set by the first failure, and a second failure always ends it.
    class Upload
    {
        public readonly Func<string> ToCatbox;
        public readonly DataObject Copy;   // what gets pasted into Imgur
        public readonly string IfItFails;
        public string FirstProblem;

        public Upload(Bitmap picture)
        {
            ToCatbox = () => Catbox.Upload(picture);
            Copy = new DataObject(DataFormats.Bitmap, picture);
            IfItFails = "Your picture is copied, so you can still paste it.";
        }

        public Upload(string video)
        {
            ToCatbox = () => Catbox.UploadVideo(video);
            Copy = new DataObject(DataFormats.FileDrop, new[] { video });
            IfItFails = "Your video is saved in Videos\\BetterSnip.";
        }
    }

    // True if the other site should be tried now.
    bool Failed(Upload upload, string site, string other, string problem)
    {
        problem = site + ": " + problem;
        if (upload.FirstProblem == null)
        {
            upload.FirstProblem = problem;
            Say(0, site + " failed, trying " + other + "...", problem, ToolTipIcon.Warning);
            return true;
        }
        TryCopy(upload.Copy);
        Say(20000, "Both uploads failed", upload.FirstProblem + "\n" + problem + "\n" + upload.IfItFails, ToolTipIcon.Error);
        return false;
    }

    // Uploads in the background and swaps what was copied for its link.
    void TryCatbox(Upload upload)
    {
        if (upload.FirstProblem == null) Say(0, "Uploading to Catbox...", "The link will show up here when it's done.", ToolTipIcon.None);
        ThreadPool.QueueUserWorkItem(delegate
        {
            string link = null, problem = null;
            try { link = upload.ToCatbox(); }
            catch (Exception e) { problem = e.Message; }
            Later(() =>
            {
                if (link == null)
                {
                    if (Failed(upload, "Catbox", "Imgur", problem)) TryImgur(upload);
                    return;
                }
                lastLink = link;
                bool copied = TryCopy(new DataObject(DataFormats.UnicodeText, link));
                Say(20000, copied ? "Uploaded, link copied" : "Uploaded, but the link couldn't be copied", link, copied ? ToolTipIcon.None : ToolTipIcon.Warning, link);
            });
        });
    }

    // Imgur no longer hands out API keys, so this opens its normal upload page and pastes into it.
    void TryImgur(Upload upload)
    {
        try { Process.Start("https://imgur.com/upload"); }
        catch (Exception e)
        {
            if (Failed(upload, "Imgur", "Catbox", e.Message)) TryCatbox(upload);
            return;
        }
        PasteIntoImgur(upload);
    }

    // Presses Ctrl+V once an Imgur page has been in front for a moment. Gives up after 20 seconds.
    void PasteIntoImgur(Upload upload)
    {
        if (pasteTimer != null) pasteTimer.Dispose();
        var timer = pasteTimer = new System.Windows.Forms.Timer { Interval = 100 };
        string before = ForegroundTitle();
        bool changed = false;   // so an Imgur tab that was already open doesn't get the paste
        int ticks = 0, readyTicks = 0;
        timer.Tick += delegate
        {
            string title = ForegroundTitle();
            changed |= title != before;
            // Case matters: while loading, the title is the lowercase address.
            readyTicks = changed && title.Contains("Imgur") ? readyTicks + 1 : 0;
            bool ready = readyTicks >= 20 && Control.ModifierKeys == Keys.None;
            if (!ready && ++ticks < 200) return;
            timer.Dispose();
            if (pasteTimer == timer) pasteTimer = null;
            // Copied again right before pasting, so nothing else you copied meanwhile ends up online.
            if (ready && TryCopy(upload.Copy))
            {
                SendKeys.SendWait("^v");
                Say(upload.FirstProblem == null ? 5000 : 20000, "Pasted into Imgur", "Your link will be on the Imgur page."
                    + (upload.FirstProblem == null ? "" : "\n" + upload.FirstProblem), ToolTipIcon.None);
                return;
            }
            string problem = ready ? "Another app is using the clipboard." : "The upload page didn't come to the front.";
            if (Failed(upload, "Imgur", "Catbox", problem)) TryCatbox(upload);
        };
        timer.Start();
    }

    static string ForegroundTitle()
    {
        var text = new StringBuilder(512);
        GetWindowText(GetForegroundWindow(), text, text.Capacity);
        return text.ToString();
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int max);

    void PickKey()
    {
        if (picker != null || overlay != null || recorder != null) return;
        using (picker = new KeyPicker())
        {
            if (picker.ShowDialog() == DialogResult.OK)
            {
                key = picker.Picked;
                try { File.WriteAllText(KeyFile, key.ToString()); }
                catch (Exception e) { MessageBox.Show("The new key works until you quit, but couldn't be saved:\n" + e.Message, "BetterSnip"); }
                ShowKey();
                TakePrintScreen();
            }
        }
        picker = null;
    }

    // Turns off "Use the Print screen key to open screen capture" in Windows, if that's the key we use.
    // A missing value counts as on, because that's the Windows 11 default. True means it was changed.
    bool TakePrintScreen()
    {
        if (key != Keys.PrintScreen) return false;
        const string name = "PrintScreenKeyForSnippingEnabled";
        try
        {
            using (var r = Registry.CurrentUser.CreateSubKey(@"Control Panel\Keyboard"))
            {
                if (0.Equals(r.GetValue(name))) return false;
                r.SetValue(name, 0, RegistryValueKind.DWord);
                return true;
            }
        }
        catch (UnauthorizedAccessException) { return false; }   // locked down; the keyboard hook still wins
        catch (System.Security.SecurityException) { return false; }
    }

    void LoadKey()
    {
        try
        {
            Keys k;
            if (File.Exists(KeyFile) && Enum.TryParse(File.ReadAllText(KeyFile).Trim(), out k) && KeyPicker.Allowed(k)) key = k;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void ShowKey()
    {
        snipItem.Text = "Snip (" + KeyName(key) + ")";
        tray.Text = "BetterSnip: press " + KeyName(key);
    }

    public static string KeyName(Keys k) { return k == Keys.PrintScreen ? "Print Screen" : k.ToString(); }

    static string RunCommand { get { return "\"" + Application.ExecutablePath + "\""; } }

    static bool StartsWithWindows()
    {
        using (var r = Registry.CurrentUser.OpenSubKey(RunKey))
            return r != null && string.Equals(r.GetValue("BetterSnip") as string, RunCommand, StringComparison.OrdinalIgnoreCase);
    }

    static void ToggleStartup()
    {
        bool on = StartsWithWindows();
        using (var r = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) r.DeleteValue("BetterSnip", false);
            else r.SetValue("BetterSnip", RunCommand);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            waiter.Unregister(null);
            if (recorder != null) { recorder.Stop(true); recorder.WaitUntilSaved(); }
            if (pasteTimer != null) pasteTimer.Dispose();
            if (notice != null) notice.Dispose();
            hook.Dispose();
            tray.Dispose();
            ui.Dispose();
        }
        base.Dispose(disposing);
    }
}

// Catbox takes uploads without an account or key and answers with a direct link to the file.
static class Catbox
{
    static string address = "https://catbox.moe/user/api.php";

    const long MaxBytes = 200000000;      // Catbox's limit
    const long ShrinkAbove = 10000000;    // smaller videos upload quickly as they are
    static readonly object oneAtATime = new object();   // they share the temporary file

    public static string Upload(Bitmap picture)
    {
        using (var stream = new MemoryStream())
        {
            picture.Save(stream, ImageFormat.Png);
            stream.Position = 0;
            return Upload(stream, "snip.png", "image/png");
        }
    }

    // Big videos are shrunk into a temporary copy first. The original is never touched.
    public static string UploadVideo(string path)
    {
        lock (oneAtATime)
        {
            string small = Path.Combine(Path.GetTempPath(), "BetterSnip upload.mp4");
            try
            {
                string best = path;
                if (new FileInfo(path).Length > ShrinkAbove)
                {
                    try
                    {
                        ShrinkToFit(path, small, MaxBytes);
                        if (new FileInfo(small).Length < new FileInfo(path).Length) best = small;
                    }
                    catch (Exception) { if (new FileInfo(path).Length > MaxBytes) throw; }   // else the original will do
                }
                using (var stream = File.OpenRead(best))
                {
                    if (stream.Length > MaxBytes) throw new InvalidDataException("The video is over Catbox's 200 MB limit.");
                    return Upload(stream, "snip.mp4", "video/mp4");
                }
            }
            finally
            {
                try { File.Delete(small); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    // The encoder can overshoot when the target is tight, so aim lower by as much as it missed.
    static void ShrinkToFit(string from, string to, long maxBytes)
    {
        long aim = maxBytes;
        for (int tries = 0; tries < 3; tries++)
        {
            Mp4Writer.Shrink(from, to, Recorder.FramesPerSecond, aim);
            long got = new FileInfo(to).Length;
            if (got <= maxBytes) return;
            aim = (long)(aim * 0.9 * maxBytes / got);
        }
    }

    static string Upload(Stream file, string name, string type)
    {
        string boundary = "BetterSnip" + Guid.NewGuid().ToString("N");
        byte[] head = Encoding.ASCII.GetBytes("--" + boundary + "\r\nContent-Disposition: form-data; name=\"reqtype\"\r\n\r\nfileupload\r\n--" + boundary
            + "\r\nContent-Disposition: form-data; name=\"fileToUpload\"; filename=\"" + name + "\"\r\nContent-Type: " + type + "\r\n\r\n");
        byte[] tail = Encoding.ASCII.GetBytes("\r\n--" + boundary + "--\r\n");

        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;   // off by default in older .NET apps
        var request = (HttpWebRequest)WebRequest.Create(address);
        request.Method = "POST";
        request.UserAgent = "BetterSnip";
        request.ContentType = "multipart/form-data; boundary=" + boundary;
        request.ContentLength = head.Length + file.Length + tail.Length;
        request.AllowWriteStreamBuffering = false;   // send as we read, so the timeout doesn't cover the whole upload
        request.ServicePoint.Expect100Continue = false;
        request.Timeout = 120000;
        using (var body = request.GetRequestStream())
        {
            body.Write(head, 0, head.Length);
            file.CopyTo(body);
            body.Write(tail, 0, tail.Length);
        }
        using (var response = Answer(request))
        using (var reader = new StreamReader(response.GetResponseStream()))
        {
            string answer = reader.ReadToEnd().Trim();
            if (!answer.StartsWith("https://files.catbox.moe/"))
                throw new InvalidDataException((answer.Length > 150 ? answer.Substring(0, 150) : answer));
            return answer;
        }
    }

    // When Catbox refuses an upload, its reason is in the body of the error page.
    static WebResponse Answer(WebRequest request)
    {
        try { return request.GetResponse(); }
        catch (WebException e)
        {
            if (e.Response == null) throw;
            string reason;
            using (var reader = new StreamReader(e.Response.GetResponseStream())) reason = reader.ReadToEnd().Trim();
            if (reason == "" || reason.StartsWith("<")) throw;
            throw new InvalidDataException(reason.Length > 150 ? reason.Substring(0, 150) : reason, e);
        }
    }
}

// The frozen screenshot covering one monitor. First you drag out a crop (or click for the whole
// screen), then you draw inside it with the marker and finish with the buttons. Cropping with the
// right button starts a recording instead.
class Overlay : Form
{
    const string Hint = "Left drag: picture\nRight drag: video\nJust click: whole screen";
    static readonly Color Green = Color.FromArgb(27, 183, 110);

    readonly Bitmap shot, canvas, dimmed;
    static readonly Color[] Palette =   // top row, then bottom row
    {
        Buttons.Red, Color.FromArgb(255, 140, 0), Color.FromArgb(255, 221, 0), Color.FromArgb(40, 200, 80), Color.White,
        Color.FromArgb(20, 120, 255), Color.FromArgb(0, 205, 225), Color.FromArgb(150, 80, 255), Color.FromArgb(255, 80, 180), Color.Black
    };
    const float MinPen = 2, MaxPen = 40;

    // Static, so the next snip starts with the pen you used last.
    static Color penColor = Buttons.Red;
    static float penSize = 5;   // before scaling

    class Stroke
    {
        public readonly List<Point> Points = new List<Point>();
        public Color Color;
        public float Width;
    }

    readonly List<Stroke> strokes = new List<Stroke>();
    readonly float scale;
    Rectangle tools, slider, colors;   // the pen settings, left of the buttons
    bool sizing;                       // dragging the size slider
    Rectangle undoButton, okButton, cancelButton, catboxButton, imgurButton;   // empty until the crop is chosen
    bool cropping = true;
    Point? cropStart;
    MouseButtons cropButton;   // left for a picture, right for a video
    Rectangle hint;
    Rectangle crop;   // while cropping, the selection so far
    Stroke current;
    Rectangle pressed, hovered;

    public event Action CopyFailed;
    public event Action<Bitmap> ImgurClicked, CatboxClicked;   // the picture is the handler's to keep
    public event Action<Rectangle, Rectangle> RecordClicked;   // the area and its monitor, in screen coordinates

    public Overlay(Rectangle screen)
    {
        shot = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
        canvas = new Bitmap(shot.Width, shot.Height, PixelFormat.Format32bppRgb);
        Redraw();
        dimmed = new Bitmap(shot);
        using (var g = Graphics.FromImage(dimmed))
        using (var shade = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
            g.FillRectangle(shade, 0, 0, dimmed.Width, dimmed.Height);

        scale = Math.Min(Buttons.ScaleFor(screen), screen.Width / 840f);   // so the row of buttons always fits

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = screen;
        TopMost = true;
        ShowInTaskbar = false;
        Text = "BetterSnip";
        Cursor = Cursors.Cross;
        PlaceHint(new Point(Cursor.Position.X - screen.X, Cursor.Position.Y - screen.Y));
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
    }

    // False means the copy failed and the overlay is still open.
    public bool Finish(bool copy)
    {
        if (copy)
        {
            try
            {
                using (var result = Result())
                    Clipboard.SetDataObject(new DataObject(DataFormats.Bitmap, result), true, 10, 50);
            }
            catch (ExternalException)
            {
                if (CopyFailed != null) CopyFailed();
                return false;   // stay open so the drawing isn't lost
            }
        }
        Close();
        return true;
    }

    // Before a crop is chosen that's the whole screen.
    Bitmap Result()
    {
        return canvas.Clone(crop.IsEmpty ? new Rectangle(Point.Empty, shot.Size) : crop, PixelFormat.Format32bppRgb);
    }

    public void Undo()
    {
        if (current != null || cropping) return;
        if (strokes.Count == 0)   // nothing left to undo but the crop itself
        {
            cropping = true;
            sizing = false;
            crop = tools = slider = colors = undoButton = okButton = cancelButton = catboxButton = imgurButton = hovered = pressed = Rectangle.Empty;
            Cursor = Cursors.Cross;
            PlaceHint(PointToClient(Cursor.Position));
            Invalidate();
            return;
        }
        strokes.RemoveAt(strokes.Count - 1);
        Redraw();
        Invalidate();
    }

    void Redraw()
    {
        using (var g = Graphics.FromImage(canvas))
        {
            var all = new Rectangle(Point.Empty, shot.Size);
            g.DrawImage(shot, all, all, GraphicsUnit.Pixel);
        }
        foreach (var s in strokes)
            for (int i = 0; i < s.Points.Count; i++) DrawSegment(s, s.Points[Math.Max(0, i - 1)], s.Points[i]);
    }

    void DrawSegment(Stroke s, Point a, Point b)
    {
        using (var g = Graphics.FromImage(canvas))
        using (var pen = new Pen(s.Color, s.Width))
        using (var brush = new SolidBrush(s.Color))
        {
            g.SetClip(crop);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (a == b) { g.FillEllipse(brush, a.X - s.Width / 2, a.Y - s.Width / 2, s.Width, s.Width); return; }
            pen.StartCap = pen.EndCap = LineCap.Round;
            g.DrawLine(pen, a, b);
        }
    }

    void AddPoint(Point p)
    {
        var points = current.Points;
        Point from = points.Count == 0 ? p : points[points.Count - 1];
        if (points.Count > 0 && from == p) return;
        points.Add(p);
        DrawSegment(current, from, p);
        var dirty = Between(from, p);
        dirty.Inflate((int)current.Width + 2, (int)current.Width + 2);
        Invalidate(dirty);
    }

    void DragCrop(Point p)
    {
        var old = crop;
        crop = Between(cropStart.Value, p);
        crop.Intersect(new Rectangle(Point.Empty, shot.Size));
        Invalidate(Rectangle.Inflate(old.IsEmpty ? crop : Rectangle.Union(old, crop), 4, 4));
    }

    void EndCrop(Point p)
    {
        DragCrop(p);
        int click = (int)(6 * scale);   // a click can wobble a little
        if (crop.Width <= click && crop.Height <= click) crop = new Rectangle(Point.Empty, shot.Size);
        cropStart = null;
        if (cropButton == MouseButtons.Right)
        {
            var area = crop;
            area.Offset(Location);
            var screen = Bounds;
            Close();
            if (RecordClicked != null) RecordClicked(area, screen);
            return;
        }
        cropping = false;
        PlaceButtons();
        Invalidate();
    }

    void PlaceButtons()
    {
        int size = (int)(60 * scale), gap = (int)(18 * scale), pad = (int)(10 * scale);
        int sliderWidth = (int)(150 * scale), colorsWidth = (int)(170 * scale);
        int toolsWidth = pad + sliderWidth + gap + colorsWidth + pad;
        var spot = Buttons.PlaceNear(crop, new Size(toolsWidth + size * 5 + gap * 8, size + Buttons.LabelHeight(scale)), shot.Size, scale);
        tools = new Rectangle(spot.X, spot.Y, toolsWidth, size);
        slider = new Rectangle(tools.X + pad, spot.Y, sliderWidth, size);
        colors = new Rectangle(slider.Right + gap, spot.Y, colorsWidth, size);
        undoButton = new Rectangle(tools.Right + gap * 2, spot.Y, size, size);
        okButton = new Rectangle(undoButton.Right + gap, spot.Y, size, size);
        cancelButton = new Rectangle(okButton.Right + gap, spot.Y, size, size);
        catboxButton = new Rectangle(cancelButton.Right + gap * 3, spot.Y, size, size);   // set apart: these put the snip online
        imgurButton = new Rectangle(catboxButton.Right + gap, spot.Y, size, size);
    }

    // Beside the cursor, flipped to the other side near the right and bottom edges.
    void PlaceHint(Point p)
    {
        var old = hint;
        int width = (int)(178 * scale), height = (int)(66 * scale), away = (int)(20 * scale);
        hint = new Rectangle(p.X + away + width > shot.Width ? p.X - away - width : p.X + away,
                             p.Y + away + height > shot.Height ? p.Y - away - height : p.Y + away, width, height);
        Invalidate(Rectangle.Inflate(old, 2, 2));
        Invalidate(Rectangle.Inflate(hint, 2, 2));
    }

    static Rectangle Between(Point a, Point b)
    {
        return Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X) + 1, Math.Max(a.Y, b.Y) + 1);
    }

    Rectangle ButtonAt(Point p)
    {
        foreach (var button in new[] { undoButton, okButton, cancelButton, catboxButton, imgurButton })
            if (Buttons.Hit(button, scale).Contains(p)) return button;
        return Rectangle.Empty;
    }

    // The knob sits where the triangle is exactly as tall as the pen is wide.
    void SlideTo(int x)
    {
        float along = Math.Max(0, Math.Min(1, (x - slider.X) / (float)slider.Width));
        penSize = MinPen + along * (MaxPen - MinPen);
        InvalidateButtons();
    }

    void PickColor(Point p)
    {
        int columns = Palette.Length / 2;
        int column = Math.Min(columns - 1, (p.X - colors.X) * columns / colors.Width);
        penColor = Palette[column + (p.Y < colors.Y + colors.Height / 2 ? 0 : columns)];
        InvalidateButtons();
    }

    void InvalidateButtons() { Invalidate(Rectangle.Inflate(Buttons.Hit(Rectangle.Union(tools, imgurButton), scale), 12, 12)); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (cropping)
        {
            if (cropStart != null || (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right)) return;
            cropButton = e.Button;
            cropStart = e.Location;
            Invalidate(Rectangle.Inflate(hint, 2, 2));   // hidden while dragging
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        pressed = ButtonAt(e.Location);
        if (!pressed.IsEmpty) return;
        if (Buttons.Hit(tools, scale).Contains(e.Location))
        {
            sizing = Rectangle.Inflate(slider, (int)(9 * scale), 0).Contains(e.Location);
            if (sizing) SlideTo(e.X);
            else if (colors.Contains(e.Location)) PickColor(e.Location);
            return;
        }
        current = new Stroke { Color = penColor, Width = penSize * scale };
        strokes.Add(current);
        AddPoint(e.Location);
        InvalidateButtons();   // hidden while drawing, so you can draw underneath them
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (cropping)
        {
            if (cropStart != null) DragCrop(e.Location);
            else PlaceHint(e.Location);
            return;
        }
        if (current != null) { AddPoint(e.Location); return; }
        if (sizing) { SlideTo(e.X); return; }
        var over = ButtonAt(e.Location);
        Cursor = over.IsEmpty && !Buttons.Hit(tools, scale).Contains(e.Location) ? Cursors.Cross : Cursors.Hand;
        if (over == hovered) return;
        hovered = over;
        InvalidateButtons();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (cropping)
        {
            if (cropStart != null && e.Button == cropButton) EndCrop(e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        if (current != null)
        {
            // A stroke that never touched the crop is invisible, so don't make undo step through it.
            bool visible = false;
            var points = current.Points;
            int reach = (int)current.Width / 2;
            for (int i = 0; i < points.Count; i++)
                visible |= Rectangle.Inflate(Between(points[Math.Max(0, i - 1)], points[i]), reach, reach).IntersectsWith(crop);
            if (!visible) strokes.Remove(current);
            current = null;
            InvalidateButtons();
            return;
        }
        if (sizing) { sizing = false; return; }
        var target = pressed;
        pressed = Rectangle.Empty;
        if (target.IsEmpty || target != ButtonAt(e.Location)) return;
        if (target == imgurButton || target == catboxButton)
        {
            var clicked = target == imgurButton ? ImgurClicked : CatboxClicked;
            var picture = Result();
            if (Finish(true) && clicked != null) clicked(picture);
            else picture.Dispose();
        }
        else if (target != undoButton) Finish(target == okButton);
        else if (strokes.Count > 0) Undo();   // unlike Ctrl+Z, extra clicks never throw away the crop
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImage(dimmed, e.ClipRectangle, e.ClipRectangle, GraphicsUnit.Pixel);
        var bright = Rectangle.Intersect(crop, e.ClipRectangle);
        if (!bright.IsEmpty) e.Graphics.DrawImage(canvas, bright, bright, GraphicsUnit.Pixel);
        bool video = cropping && cropStart != null && cropButton == MouseButtons.Right;
        if (!crop.IsEmpty) e.Graphics.DrawRectangle(video ? Pens.Red : Pens.White, crop.X - 1, crop.Y - 1, crop.Width + 1, crop.Height + 1);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (cropping && cropStart == null)
            using (var font = new Font("Segoe UI", 14 * scale, FontStyle.Bold, GraphicsUnit.Pixel))
                Buttons.TextBox(e.Graphics, hint, Hint, font, scale);
        if (cropping || current != null) return;
        PaintTools(e.Graphics);
        Buttons.Undo(e.Graphics, undoButton, undoButton == hovered, strokes.Count > 0);
        Buttons.Check(e.Graphics, okButton, okButton == hovered);
        Buttons.Cross(e.Graphics, cancelButton, cancelButton == hovered);
        Buttons.UpArrow(e.Graphics, catboxButton, catboxButton == hovered, Buttons.Purple);
        Buttons.UpArrow(e.Graphics, imgurButton, imgurButton == hovered, Green);
        Buttons.Label(e.Graphics, undoButton, "Undo", scale);
        Buttons.Label(e.Graphics, okButton, "Copy", scale);
        Buttons.Label(e.Graphics, cancelButton, "Cancel", scale);
        Buttons.Label(e.Graphics, catboxButton, "Catbox", scale);
        Buttons.Label(e.Graphics, imgurButton, "Imgur", scale);
    }

    void PaintTools(Graphics g)
    {
        using (var back = new SolidBrush(Color.FromArgb(200, 20, 22, 26)))
        using (var shape = Buttons.Rounded(tools, 10 * scale))
            g.FillPath(back, shape);

        float middle = slider.Y + slider.Height / 2f, thin = MinPen * scale / 2, thick = MaxPen * scale / 2;
        float knob = slider.X + (penSize - MinPen) / (MaxPen - MinPen) * slider.Width;
        using (var rest = new SolidBrush(Color.FromArgb(110, 116, 130)))
        using (var used = new SolidBrush(penColor))
        using (var edge = new Pen(Color.FromArgb(190, 195, 205), scale))
        using (var triangle = new GraphicsPath())
        {
            triangle.AddPolygon(new[] { new PointF(slider.X, middle - thin), new PointF(slider.Right, middle - thick),
                                        new PointF(slider.Right, middle + thick), new PointF(slider.X, middle + thin) });
            g.FillPath(rest, triangle);
            var state = g.Save();
            g.SetClip(new RectangleF(slider.X, slider.Y, knob - slider.X, slider.Height), CombineMode.Intersect);
            g.FillPath(used, triangle);
            g.Restore(state);
            g.DrawPath(edge, triangle);   // keeps black visible on the dark panel
        }
        using (var grip = Buttons.Rounded(new RectangleF(knob - 4 * scale, middle - 25 * scale, 8 * scale, 50 * scale), 3.5f * scale))
        using (var outline = new Pen(Color.FromArgb(20, 22, 26), 1.5f * scale))
        {
            g.FillPath(Brushes.White, grip);
            g.DrawPath(outline, grip);
        }

        int columns = Palette.Length / 2;
        float cellWidth = colors.Width / (float)columns, cellHeight = colors.Height / 2f;
        for (int i = 0; i < Palette.Length; i++)
        {
            float x = colors.X + (i % columns + .5f) * cellWidth, y = colors.Y + (i / columns + .5f) * cellHeight, radius = 9 * scale;
            using (var fill = new SolidBrush(Palette[i]))
            using (var edge = new Pen(Color.FromArgb(150, 155, 165), scale))
            using (var ring = new Pen(Color.White, 2.5f * scale))
            {
                g.FillEllipse(fill, x - radius, y - radius, radius * 2, radius * 2);
                g.DrawEllipse(edge, x - radius, y - radius, radius * 2, radius * 2);
                radius += 3.5f * scale;
                if (Palette[i] == penColor) g.DrawEllipse(ring, x - radius, y - radius, radius * 2, radius * 2);
            }
        }
        Buttons.Label(g, slider, "Size", scale);
        Buttons.Label(g, colors, "Color", scale);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { shot.Dispose(); canvas.Dispose(); dimmed.Dispose(); }
        base.Dispose(disposing);
    }
}

// The round buttons, shared by the drawing screen and the recording bar.
static class Buttons
{
    public static readonly Color Red = Color.FromArgb(255, 30, 30);
    public static readonly Color Purple = Color.FromArgb(139, 92, 246);
    public static readonly Color Blue = Color.FromArgb(20, 120, 255);
    static readonly Color Gray = Color.FromArgb(70, 74, 84);

    public static float ScaleFor(Rectangle screen) { return Math.Max(1f, Math.Min(screen.Width, screen.Height) / 1080f); }

    public static int LabelHeight(float scale) { return (int)(24 * scale); }

    // The label counts as part of the button.
    public static Rectangle Hit(Rectangle r, float scale)
    {
        if (!r.IsEmpty) r.Height += LabelHeight(scale);
        return r;
    }

    // Below the area if there's room, else above it, else inside its bottom edge clear of the taskbar.
    public static Point PlaceNear(Rectangle area, Size size, Size screen, float scale)
    {
        int gap = (int)(18 * scale);
        int y = area.Bottom + gap;
        if (y + size.Height + gap > screen.Height) y = area.Top - gap - size.Height;
        if (y < gap) y = Math.Min(area.Bottom, screen.Height - (int)(52 * scale)) - gap - size.Height;
        int x = Math.Max(gap, Math.Min(screen.Width - gap - size.Width, area.X + (area.Width - size.Width) / 2));
        return new Point(x, y);
    }

    public static void Check(Graphics g, Rectangle r, bool hovered)
    {
        Draw(g, r, hovered, Blue, new[] { new PointF(.27f, .53f), new PointF(.43f, .69f), new PointF(.74f, .34f) });
    }

    public static void Cross(Graphics g, Rectangle r, bool hovered)
    {
        Draw(g, r, hovered, Red, new[] { new PointF(.32f, .32f), new PointF(.68f, .68f) },
                                 new[] { new PointF(.68f, .32f), new PointF(.32f, .68f) });
    }

    public static void UpArrow(Graphics g, Rectangle r, bool hovered, Color color)
    {
        Draw(g, r, hovered, color, new[] { new PointF(.50f, .74f), new PointF(.50f, .28f) },
                                   new[] { new PointF(.30f, .47f), new PointF(.50f, .27f), new PointF(.70f, .47f) });
    }

    // Faded when there is nothing to undo.
    public static void Undo(Graphics g, Rectangle r, bool hovered, bool enabled)
    {
        if (enabled && hovered) r.Inflate(r.Width / 16, r.Width / 16);
        var white = Color.FromArgb(enabled ? 255 : 90, Color.White);
        using (var fill = new SolidBrush(Color.FromArgb(enabled ? 255 : 130, Gray)))
        using (var ring = new Pen(white, r.Width / 20f))
        using (var mark = new Pen(white, r.Width / 11f))
        using (var arrow = new GraphicsPath())
        {
            mark.StartCap = mark.EndCap = LineCap.Round;
            mark.LineJoin = LineJoin.Round;
            g.FillEllipse(fill, r);
            g.DrawEllipse(ring, r);
            // One path, so the faded version has no darker spots where lines overlap.
            Func<float, float, PointF> at = (x, y) => new PointF(r.X + x * r.Width, r.Y + y * r.Height);
            arrow.AddLines(new[] { at(.40f, .26f), at(.27f, .40f), at(.40f, .54f) });
            arrow.StartFigure();
            arrow.AddLine(at(.27f, .40f), at(.56f, .40f));
            arrow.AddArc(r.X + .41f * r.Width, r.Y + .40f * r.Height, .30f * r.Width, .30f * r.Height, 270, 180);
            arrow.AddLine(at(.56f, .70f), at(.42f, .70f));
            g.DrawPath(mark, arrow);
        }
    }

    static void Draw(Graphics g, Rectangle r, bool hovered, Color color, params PointF[][] lines)
    {
        if (hovered) r.Inflate(r.Width / 16, r.Width / 16);
        using (var fill = new SolidBrush(color))
        using (var ring = new Pen(Color.White, r.Width / 20f))
        using (var mark = new Pen(Color.White, r.Width / 9f))
        {
            mark.StartCap = mark.EndCap = LineCap.Round;
            mark.LineJoin = LineJoin.Round;
            g.FillEllipse(fill, r);
            g.DrawEllipse(ring, r);
            foreach (var line in lines)
                g.DrawLines(mark, Array.ConvertAll(line, p => new PointF(r.X + p.X * r.Width, r.Y + p.Y * r.Height)));
        }
    }

    public static void Label(Graphics g, Rectangle button, string text, float scale)
    {
        using (var font = new Font("Segoe UI", 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            var size = g.MeasureString(text, font);
            TextBox(g, new RectangleF(button.X + (button.Width - size.Width) / 2, button.Bottom + 5 * scale, size.Width, size.Height), text, font, scale);
        }
    }

    // White text on a dark box, readable over anything.
    public static void TextBox(Graphics g, RectangleF r, string text, Font font, float scale)
    {
        using (var back = new SolidBrush(Color.FromArgb(200, 20, 22, 26)))
        using (var shape = Rounded(r, 5 * scale))
            g.FillPath(back, shape);
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            g.DrawString(text, font, Brushes.White, r, format);
    }

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

// A message in the bottom right corner. Never takes focus and, like the recording bar, never shows up in a snip or video.
class Notice : RecordOverlay
{
    readonly float scale;
    readonly string title, text;
    readonly Color accent;
    readonly Font titleFont, textFont;
    readonly RectangleF titleArea, textArea;
    readonly Rectangle open, close;   // open is empty if there's no link
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

    public event Action OpenClicked;

    public Notice(Screen screen, int ms, string title, string text, ToolTipIcon icon, bool link) : base(Rectangle.Empty)
    {
        this.title = title;
        this.text = text;
        scale = Buttons.ScaleFor(screen.Bounds);
        accent = icon == ToolTipIcon.Error ? Buttons.Red : icon == ToolTipIcon.Warning ? Color.Orange : Buttons.Blue;
        titleFont = new Font("Segoe UI", 16 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        textFont = new Font("Segoe UI", 14 * scale, GraphicsUnit.Pixel);

        float left = 20 * scale, wide = 320 * scale, y = 14 * scale;
        using (var g = Graphics.FromHwnd(IntPtr.Zero))
        {
            titleArea = new RectangleF(left, y, wide, g.MeasureString(title, titleFont, (int)wide).Height + 1);
            textArea = new RectangleF(left, titleArea.Bottom + 3 * scale, wide, g.MeasureString(text, textFont, (int)wide).Height + 1);
        }
        y = textArea.Bottom;
        if (link)
        {
            open = new Rectangle((int)left, (int)(y + 10 * scale), (int)(110 * scale), (int)(34 * scale));
            y = open.Bottom;
        }
        var size = new Size((int)(384 * scale), (int)(y + 14 * scale));
        close = new Rectangle((int)(size.Width - 36 * scale), (int)(8 * scale), (int)(28 * scale), (int)(28 * scale));
        var work = screen.WorkingArea;
        int gap = (int)(16 * scale);
        Bounds = new Rectangle(work.Right - gap - size.Width, work.Bottom - gap - size.Height, size.Width, size.Height);
        BackColor = Color.FromArgb(32, 34, 40);
        using (var shape = Buttons.Rounded(new Rectangle(Point.Empty, size), 12 * scale)) Region = new Region(shape);

        if (ms == 0) return;
        timer.Interval = ms;
        timer.Tick += delegate
        {
            if (Bounds.Contains(Cursor.Position)) timer.Interval = 2000;   // still being read
            else Dispose();
        };
        timer.Start();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Cursor = open.Contains(e.Location) || close.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        bool opening = open.Contains(e.Location);
        if (!opening && !close.Contains(e.Location)) return;
        Dispose();
        if (opening && OpenClicked != null) OpenClicked();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bar = new SolidBrush(accent)) g.FillRectangle(bar, 0, 0, 6 * scale, Height);
        g.DrawString(title, titleFont, Brushes.White, titleArea);
        g.DrawString(text, textFont, Brushes.Gainsboro, textArea);
        using (var pen = new Pen(Color.Gainsboro, 2 * scale))
        {
            var x = Rectangle.Inflate(close, -close.Width / 3, -close.Height / 3);
            g.DrawLine(pen, x.Left, x.Top, x.Right, x.Bottom);
            g.DrawLine(pen, x.Left, x.Bottom, x.Right, x.Top);
        }
        if (open.IsEmpty) return;
        using (var fill = new SolidBrush(Buttons.Blue))
        using (var shape = Buttons.Rounded(open, 7 * scale))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.FillPath(fill, shape);
            g.DrawString("Open link", textFont, Brushes.White, open, format);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Dispose(); titleFont.Dispose(); textFont.Dispose(); }
        base.Dispose(disposing);
    }
}

class KeyPicker : Form
{
    public Keys Picked;
    readonly Label label = new Label();

    public KeyPicker()
    {
        Text = "BetterSnip";
        Font = new Font("Segoe UI", 11);
        ClientSize = new Size(440, 130);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        label.Dock = DockStyle.Fill;
        label.TextAlign = ContentAlignment.MiddleCenter;
        label.Text = "Press the key you want to snip with.\n(Esc to cancel)";
        Controls.Add(label);
    }

    public void Offer(Keys k)
    {
        if (k == Keys.Escape) { DialogResult = DialogResult.Cancel; return; }
        if (!Allowed(k)) { label.Text = "You need " + k + " for normal typing.\nTry an F key, Print Screen, Pause or Insert."; return; }
        Picked = k;
        DialogResult = DialogResult.OK;
    }

    public static bool IsModifier(Keys k)
    {
        return (k >= Keys.LShiftKey && k <= Keys.RMenu) || (k >= Keys.ShiftKey && k <= Keys.Menu) || k == Keys.LWin || k == Keys.RWin;
    }

    // The key stops doing its usual job everywhere, so only offer ones people can spare.
    public static bool Allowed(Keys k)
    {
        return (k >= Keys.F1 && k <= Keys.F24) || (k >= Keys.NumPad0 && k <= Keys.Divide)
            || k == Keys.PrintScreen || k == Keys.Pause || k == Keys.Scroll || k == Keys.Insert || k == Keys.Home || k == Keys.End
            || k == Keys.PageUp || k == Keys.PageDown || k == Keys.Apps
            || (k >= Keys.BrowserBack && k <= Keys.LaunchApplication2);
    }
}

// A low-level hook rather than RegisterHotKey: Windows 11 gives Print Screen to its own Snipping Tool,
// and the hook gets there first even before the setting change in TakePrintScreen has kicked in.
class KeyboardHook : IDisposable
{
    public delegate bool Handler(Keys key, bool ctrl, bool otherModifier);
    delegate IntPtr HookProc(int code, IntPtr msg, IntPtr data);

    readonly Handler handler;
    readonly HookProc proc;   // kept in a field so it isn't garbage collected
    readonly IntPtr hook;
    readonly HashSet<int> swallowed = new HashSet<int>();

    public KeyboardHook(Handler handler)
    {
        this.handler = handler;
        proc = OnHook;
        hook = SetWindowsHookEx(13, proc, GetModuleHandle(null), 0);   // WH_KEYBOARD_LL
        if (hook == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
    }

    IntPtr OnHook(int code, IntPtr msg, IntPtr data)
    {
        if (code >= 0)
        {
            int vk = Marshal.ReadInt32(data);
            bool up = (int)msg == 0x101 || (int)msg == 0x105;   // WM_KEYUP, WM_SYSKEYUP
            if (up) { if (swallowed.Remove(vk)) return (IntPtr)1; }
            else if (swallowed.Contains(vk)) return (IntPtr)1;  // held down: ignore auto-repeat
            else if (handler((Keys)vk, Down(Keys.ControlKey), Down(Keys.ShiftKey) || Down(Keys.Menu) || Down(Keys.LWin) || Down(Keys.RWin)))
            {
                swallowed.Add(vk);
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(hook, code, msg, data);
    }

    static bool Down(Keys k) { return GetAsyncKeyState((int)k) < 0; }

    public void Dispose() { UnhookWindowsHookEx(hook); }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr msg, IntPtr data);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
}
