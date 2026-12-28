// Records part of the screen to an mp4 with the H.264 encoder that ships with Windows (Media Foundation).
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

class Recorder
{
    const int FramesPerSecond = 30;
    const long Second = 10000000;   // Media Foundation counts in 100 ns units

    readonly Rectangle area;
    readonly string path;
    readonly Thread thread;
    readonly RecordFrame frame;
    readonly RecordBar bar;
    volatile bool stopping, keep;

    // Path of the finished video (null if discarded or failed) and the error, if any. Raised off the UI thread.
    public event Action<string, Exception> Finished;

    public Recorder(Rectangle wanted, Rectangle screen, string folder)
    {
        area = Fit(wanted, screen);
        path = Path.Combine(folder, "Snip " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss") + ".mp4");
        frame = new RecordFrame(area, screen);
        bar = new RecordBar(area, screen);
        bar.Done += Stop;
        thread = new Thread(Run) { Name = "Recorder" };
    }

    public void Start()
    {
        frame.Show();
        bar.Show();
        thread.Start();
    }

    public void Stop(bool keepVideo)
    {
        if (stopping) return;
        keep = keepVideo;
        stopping = true;
        frame.Dispose();
        bar.Dispose();
    }

    public void WaitUntilSaved() { thread.Join(10000); }

    // H.264 needs even sizes, and the encoder refuses tiny ones.
    public static Rectangle Fit(Rectangle r, Rectangle screen)
    {
        const int min = 64;
        r.Width = Math.Max(min, r.Width & ~1);
        r.Height = Math.Max(min, r.Height & ~1);
        r.X = Math.Max(screen.Left, Math.Min(r.X, screen.Right - r.Width));
        r.Y = Math.Max(screen.Top, Math.Min(r.Y, screen.Bottom - r.Height));
        return r;
    }

    void Run()
    {
        Exception error = null;
        timeBeginPeriod(1);   // otherwise Sleep(1) can take 15 ms
        try
        {
            Thread.Sleep(150);   // let the dimmed overlay finish disappearing
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            Capture();
        }
        catch (Exception e) { error = e; }
        timeEndPeriod(1);

        bool saved = error == null && keep;
        if (!saved)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (Finished != null) Finished(saved ? path : null, error);
    }

    void Capture()
    {
        using (var image = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb))
        using (var writer = new Mp4Writer(path, area.Width, area.Height, FramesPerSecond))
        {
            var clock = Stopwatch.StartNew();
            long next = 0;
            bool any = false;
            do
            {
                while (clock.Elapsed.Ticks < next && !(stopping && any)) Thread.Sleep(1);
                long now = clock.Elapsed.Ticks;   // .NET ticks are 100 ns too
                next = Math.Max(next + Second / FramesPerSecond, now);   // too slow? skip frames, don't queue them
                if (!Grab(image)) continue;
                writer.Write(image, now, Second / FramesPerSecond);
                any = true;
            } while (!stopping);
            if (!any) throw new InvalidOperationException("Windows didn't allow the screen to be captured.");
            writer.Finish();
        }
    }

    // False while the screen can't be read, such as during a UAC prompt or the lock screen.
    bool Grab(Bitmap image)
    {
        using (var g = Graphics.FromImage(image))
        {
            try { g.CopyFromScreen(area.Location, Point.Empty, area.Size); }
            catch (System.ComponentModel.Win32Exception) { return false; }

            var cursor = new CURSORINFO { size = Marshal.SizeOf(typeof(CURSORINFO)) };
            ICONINFO icon;
            if (GetCursorInfo(ref cursor) && cursor.flags == 1 && GetIconInfo(cursor.handle, out icon))
            {
                if (icon.mask != IntPtr.Zero) DeleteObject(icon.mask);
                if (icon.color != IntPtr.Zero) DeleteObject(icon.color);
                IntPtr dc = g.GetHdc();
                DrawIconEx(dc, cursor.x - icon.hotX - area.X, cursor.y - icon.hotY - area.Y, cursor.handle, 0, 0, 0, IntPtr.Zero, 3);
                g.ReleaseHdc(dc);
            }
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)] struct CURSORINFO { public int size, flags; public IntPtr handle; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct ICONINFO { public int isIcon, hotX, hotY; public IntPtr mask, color; }
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("winmm.dll")] static extern int timeBeginPeriod(int ms);
    [DllImport("winmm.dll")] static extern int timeEndPeriod(int ms);
}

// Something that floats over the screen while recording: never takes focus, never shows up in the video.
class RecordOverlay : Form
{
    public RecordOverlay(Rectangle bounds)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        ShowInTaskbar = false;
        Text = "BetterSnip recording";
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x80 | 0x8;   // WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, 0x11);   // WDA_EXCLUDEFROMCAPTURE, Windows 10 2004 and later
    }

    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
}

// A red outline around what's being recorded. The middle is a hole, so clicks go to whatever is there.
class RecordFrame : RecordOverlay
{
    const int Thickness = 3;

    public RecordFrame(Rectangle area, Rectangle screen) : base(Rectangle.Intersect(Rectangle.Inflate(area, Thickness, Thickness), screen))
    {
        BackColor = Buttons.Red;
        var hole = Rectangle.Intersect(area, Rectangle.Inflate(Bounds, -Thickness, -Thickness));
        hole.Offset(-Bounds.X, -Bounds.Y);
        var outline = new Region(new Rectangle(Point.Empty, Bounds.Size));
        outline.Exclude(hole);
        Region = outline;
    }
}

// The time so far, a check to finish and an X to throw the video away. Drag it if it's in the way.
class RecordBar : RecordOverlay
{
    readonly float scale;
    readonly Rectangle ok, cancel;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 250 };
    Rectangle pressed, hovered;
    Point? dragFrom;

    public event Action<bool> Done;

    public RecordBar(Rectangle area, Rectangle screen) : base(Place(area, screen))
    {
        scale = Buttons.ScaleFor(screen);
        int size = (int)(44 * scale), y = (int)(10 * scale);
        ok = new Rectangle((int)(98 * scale), y, size, size);
        cancel = new Rectangle((int)(164 * scale), y, size, size);
        BackColor = Color.FromArgb(32, 34, 40);
        using (var shape = Buttons.Rounded(new Rectangle(Point.Empty, Size), 14 * scale)) Region = new Region(shape);
        timer.Tick += delegate { Invalidate(); };
        timer.Start();
    }

    static Rectangle Place(Rectangle area, Rectangle screen)
    {
        float scale = Buttons.ScaleFor(screen);
        var size = new Size((int)(226 * scale), (int)(82 * scale));
        area.Offset(-screen.X, -screen.Y);
        var spot = Buttons.PlaceNear(area, size, screen.Size, scale);
        spot.Offset(screen.Location);
        return new Rectangle(spot, size);
    }

    Rectangle ButtonAt(Point p)
    {
        foreach (var b in new[] { ok, cancel }) if (Buttons.Hit(b, scale).Contains(p)) return b;
        return Rectangle.Empty;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        pressed = ButtonAt(e.Location);
        if (pressed.IsEmpty) dragFrom = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragFrom != null) { Location = new Point(Left + e.X - dragFrom.Value.X, Top + e.Y - dragFrom.Value.Y); return; }
        hovered = ButtonAt(e.Location);
        Cursor = hovered.IsEmpty ? Cursors.SizeAll : Cursors.Hand;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { hovered = Rectangle.Empty; Invalidate(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        dragFrom = null;
        var target = pressed;
        pressed = Rectangle.Empty;
        if (!target.IsEmpty && target == ButtonAt(e.Location) && Done != null) Done(target == ok);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float dot = 12 * scale, middle = ok.Y + ok.Height / 2f;
        using (var red = new SolidBrush(Buttons.Red)) g.FillEllipse(red, 16 * scale, middle - dot / 2, dot, dot);
        using (var font = new Font("Segoe UI", 17 * scale, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var format = new StringFormat { LineAlignment = StringAlignment.Center })
            g.DrawString((int)clock.Elapsed.TotalMinutes + clock.Elapsed.ToString(@"\:ss"), font, Brushes.White, 34 * scale, middle, format);
        Buttons.Check(g, ok, ok == hovered);
        Buttons.Cross(g, cancel, cancel == hovered);
        Buttons.Label(g, ok, "Done", scale);
        Buttons.Label(g, cancel, "Discard", scale);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}

// Create, use and dispose on one background thread.
class Mp4Writer : IDisposable
{
    static readonly Guid MajorType = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static readonly Guid Subtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid Bitrate = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    static readonly Guid Interlace = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    static readonly Guid FrameSize = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly Guid FrameRate = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    static readonly Guid PixelAspect = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    static readonly Guid Stride = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    static readonly Guid Video = new Guid("73646976-0000-0010-8000-00aa00389b71");
    static readonly Guid H264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
    static readonly Guid Rgb32 = new Guid("00000016-0000-0010-8000-00aa00389b71");

    readonly int width, height, stream;
    IMFSinkWriter writer;

    public Mp4Writer(string path, int width, int height, int fps)
    {
        this.width = width;
        this.height = height;
        MFStartup(0x20070, 0);
        try
        {
            MFCreateSinkWriterFromURL(path, IntPtr.Zero, IntPtr.Zero, out writer);
            var output = NewType(H264, fps);
            output.SetUINT32(Bitrate, (int)Math.Max(1000000, Math.Min(20000000, (long)width * height * fps / 8)));
            writer.AddStream(output, out stream);
            var input = NewType(Rgb32, fps);
            input.SetUINT32(Stride, width * 4);   // positive: top row first
            writer.SetInputMediaType(stream, input, IntPtr.Zero);
            writer.BeginWriting();
            Marshal.ReleaseComObject(output);
            Marshal.ReleaseComObject(input);
        }
        catch { Dispose(); throw; }
    }

    IMFMediaType NewType(Guid subtype, int fps)
    {
        IMFMediaType type;
        MFCreateMediaType(out type);
        type.SetGUID(MajorType, Video);
        type.SetGUID(Subtype, subtype);
        type.SetUINT32(Interlace, 2);   // progressive
        type.SetUINT64(FrameSize, (long)width << 32 | (uint)height);
        type.SetUINT64(FrameRate, (long)fps << 32 | 1);
        type.SetUINT64(PixelAspect, 1L << 32 | 1);
        return type;
    }

    public void Write(Bitmap image, long time, long duration)
    {
        IMFMediaBuffer buffer = null;
        IMFSample sample = null;
        int bytes = width * height * 4;
        try
        {
            MFCreateMemoryBuffer(bytes, out buffer);
            IntPtr target;
            int max, length;
            buffer.Lock(out target, out max, out length);
            var data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            CopyMemory(target, data.Scan0, (UIntPtr)(uint)bytes);
            image.UnlockBits(data);
            buffer.Unlock();
            buffer.SetCurrentLength(bytes);
            MFCreateSample(out sample);
            sample.AddBuffer(buffer);
            sample.SetSampleTime(time);
            sample.SetSampleDuration(duration);
            writer.WriteSample(stream, sample);
        }
        finally
        {
            if (sample != null) Marshal.ReleaseComObject(sample);
            if (buffer != null) Marshal.ReleaseComObject(buffer);
        }
    }

    public void Finish() { writer.FinalizeFile(); }

    public void Dispose()
    {
        if (writer != null) Marshal.ReleaseComObject(writer);
        writer = null;
        MFShutdown();
    }

    [DllImport("mfplat.dll", PreserveSig = false)] static extern void MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll", PreserveSig = false)] static extern void MFCreateMediaType(out IMFMediaType type);
    [DllImport("mfplat.dll", PreserveSig = false)] static extern void MFCreateSample(out IMFSample sample);
    [DllImport("mfplat.dll", PreserveSig = false)] static extern void MFCreateMemoryBuffer(int bytes, out IMFMediaBuffer buffer);
    [DllImport("mfreadwrite.dll", PreserveSig = false, CharSet = CharSet.Unicode)]
    static extern void MFCreateSinkWriterFromURL(string path, IntPtr stream, IntPtr attributes, out IMFSinkWriter writer);
    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] static extern void CopyMemory(IntPtr to, IntPtr from, UIntPtr bytes);

    // COM calls go by position, so unused methods are kept as numbered placeholders and the unused tail is left off.
    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaType
    {
        void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7(); void _8(); void _9();
        void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18();
        void SetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid key, int value);
        void SetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid key, long value);
        void _21();
        void SetGUID([MarshalAs(UnmanagedType.LPStruct)] Guid key, [MarshalAs(UnmanagedType.LPStruct)] Guid value);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample
    {
        void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7(); void _8(); void _9(); void _10();
        void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18(); void _19(); void _20();
        void _21(); void _22(); void _23(); void _24(); void _25(); void _26(); void _27(); void _28(); void _29(); void _30();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime();
        void SetSampleTime(long time);
        void GetSampleDuration();
        void SetSampleDuration(long duration);
        void GetBufferCount(); void GetBufferByIndex(); void ConvertToContiguousBuffer();
        void AddBuffer(IMFMediaBuffer buffer);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        void Lock(out IntPtr data, out int max, out int length);
        void Unlock();
        void GetCurrentLength();
        void SetCurrentLength(int length);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSinkWriter
    {
        void AddStream(IMFMediaType type, out int index);
        void SetInputMediaType(int index, IMFMediaType type, IntPtr parameters);
        void BeginWriting();
        void WriteSample(int index, IMFSample sample);
        void SendStreamTick(); void PlaceMarker(); void NotifyEndOfSegment(); void Flush();
        void FinalizeFile();
    }
}
