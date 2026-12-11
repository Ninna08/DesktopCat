// TaskbarCat - a little cat that lives on your desktop.
// Builds with the C# compiler that ships with Windows (see build.bat). C# 5 syntax only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TaskbarCat
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (Mutex m = new Mutex(true, "TaskbarCat_single_instance", out first))
            {
                if (!first) return;
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                try { Application.Run(new CatForm()); }
                catch (Exception ex) { MessageBox.Show(ex.ToString(), "TaskbarCat stopped"); }
            }
        }
    }

    // Rows of assets\cat_atlas.png (must match the atlas).
    enum Anim { Idle, Walk, Run, Sit, LieDown, Sleep, Jump, Play, Bat, Crouch, Stretch }

    enum Posture { Standing, Sitting, Lying }

    class Particle
    {
        public bool Heart;
        public float X, Y, Age;
    }

    class CatForm : Form
    {
        const int CW = 224, CH = 160, AX = 112, BASE = 154, PAD = 50;
        static readonly int[] FrameCounts = { 2, 8, 8, 5, 3, 1, 8, 4, 3, 1, 5 };

        // sprites: [anim][frame][0 = facing right, 1 = facing left]
        Bitmap[][][] sprites;
        Bitmap atlas, canvas;
        float scale = 1f, dpi = 1f, size = 0.8f;

        // world state (x,y = point between the paws, in screen pixels)
        float x, y;
        int facing = 1;
        Anim anim = Anim.Idle;
        int frame;
        float breath, wiggle;
        Posture posture = Posture.Standing;
        IntPtr perch = IntPtr.Zero;     // window we are standing on, zero = taskbar
        Native.RECT perchRect;
        Rectangle area;                 // working area of the current monitor
        bool airborne;

        // behaviour
        readonly Stack<IEnumerator> routines = new Stack<IEnumerator>();
        readonly Random rng = new Random();
        readonly Stopwatch clock = Stopwatch.StartNew();
        double now, last;
        float dt;
        readonly List<Particle> particles = new List<Particle>();

        // mouse
        bool pressed, dragging;
        Point pressAt, lastCursor;
        float cursorSpeed;
        double chaseReadyAt = 20, lastClickAt;
        int quickClicks;

        // options
        bool chaseEnabled = true, climbEnabled = true, quiet = false, hiddenByUser = false;
        bool hiddenByFullscreen, menuOpen;
        double nextFullscreenCheck, nextTopmost;
        string lastRenderKey = "";

        System.Windows.Forms.Timer timer;
        NotifyIcon tray;
        ContextMenuStrip menu;

        public CatForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "TaskbarCat";

            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f;
            Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("cat_atlas.png");
            if (s == null) throw new InvalidOperationException("cat_atlas.png was not embedded. Run build.bat.");
            atlas = new Bitmap(s);

            LoadSettings();
            BuildSprites();

            area = Screen.PrimaryScreen.WorkingArea;
            x = area.Left + area.Width * 0.7f;
            y = area.Bottom;
            Bounds = new Rectangle((int)x, area.Bottom - canvas.Height, canvas.Width, canvas.Height);

            BuildMenu();
            tray = new NotifyIcon();
            tray.Icon = MakeIcon();
            tray.Text = "TaskbarCat";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate { SetHidden(false); Start(ComeHere()); };

            lastCursor = Cursor.Position;
            timer = new System.Windows.Forms.Timer();
            timer.Interval = 15;
            timer.Tick += OnTick;
            timer.Start();
        }

        // ------------------------------------------------------------ window setup

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW |
                              Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
                if (quiet) cp.ExStyle |= Native.WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        void SetQuiet(bool value)
        {
            quiet = value;
            int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
            ex = value ? (ex | Native.WS_EX_TRANSPARENT) : (ex & ~Native.WS_EX_TRANSPARENT);
            Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, ex);
            if (value && !airborne && !dragging) Start(Nap(600));
            SaveSettings();
        }

        // ------------------------------------------------------------ sprites

        void BuildSprites()
        {
            scale = size * dpi;
            int w = (int)Math.Round(CW * scale), h = (int)Math.Round(CH * scale);
            if (sprites != null)
                foreach (Bitmap[][] a in sprites) foreach (Bitmap[] f in a) foreach (Bitmap b in f) b.Dispose();

            sprites = new Bitmap[FrameCounts.Length][][];
            for (int a = 0; a < FrameCounts.Length; a++)
            {
                sprites[a] = new Bitmap[FrameCounts[a]][];
                for (int f = 0; f < FrameCounts[a]; f++)
                {
                    Bitmap right = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(right))
                    using (ImageAttributes ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(atlas, new Rectangle(0, 0, w, h), f * CW, a * CH, CW, CH, GraphicsUnit.Pixel, ia);
                    }
                    Bitmap left = (Bitmap)right.Clone();
                    left.RotateFlip(RotateFlipType.RotateNoneFlipX);
                    sprites[a][f] = new Bitmap[] { right, left };
                }
            }
            if (canvas != null) canvas.Dispose();
            canvas = new Bitmap(w, (int)Math.Round((CH + PAD) * scale), PixelFormat.Format32bppArgb);
            lastRenderKey = "";
        }

        Icon MakeIcon()
        {
            using (Bitmap b = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    // head of the first idle frame
                    g.DrawImage(atlas, new Rectangle(0, 0, 32, 32), new Rectangle(118, 12, 72, 72), GraphicsUnit.Pixel);
                }
                return Icon.FromHandle(b.GetHicon());
            }
        }

        // ------------------------------------------------------------ main loop

        void OnTick(object sender, EventArgs e)
        {
            now = clock.Elapsed.TotalSeconds;
            dt = (float)Math.Min(0.05, now - last);
            last = now;

            if (now >= nextFullscreenCheck)
            {
                nextFullscreenCheck = now + 0.5;
                bool full = FullscreenAppActive();
                if (full != hiddenByFullscreen) { hiddenByFullscreen = full; ApplyVisibility(); }
            }
            if (hiddenByUser || hiddenByFullscreen) return;

            if (now >= nextTopmost && !menuOpen)
            {
                nextTopmost = now + 2;
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }

            Point c = Cursor.Position;
            if (dt > 0)
            {
                float v = (float)Math.Sqrt(Sq(c.X - lastCursor.X) + Sq(c.Y - lastCursor.Y)) / dt;
                cursorSpeed = cursorSpeed * 0.85f + v * 0.15f;
            }
            lastCursor = c;

            if (!dragging)
            {
                area = Screen.FromPoint(new Point((int)x, (int)y - 5)).WorkingArea;
                CheckSupport();
                MaybeNoticeCursor(c);
                StepRoutine();
            }
            UpdateParticles();
            Render();
        }

        static float Sq(float v) { return v * v; }

        void Start(IEnumerator routine)
        {
            routines.Clear();
            wiggle = 0; breath = 0;
            routines.Push(routine);
        }

        // Runs one step. A routine may yield another routine to run it first.
        void StepRoutine()
        {
            if (routines.Count == 0) routines.Push(airborne ? Fall(0) : Choose());
            IEnumerator r = routines.Peek();
            if (!r.MoveNext()) { routines.Pop(); return; }
            IEnumerator child = r.Current as IEnumerator;
            if (child != null) routines.Push(child);
        }

        void CheckSupport()
        {
            if (airborne) return;
            if (perch == IntPtr.Zero) { y = area.Bottom; return; }
            Native.RECT r;
            bool ok = Native.IsWindow(perch) && Native.IsWindowVisible(perch) && !Native.IsIconic(perch)
                      && Native.FrameRect(perch, out r)
                      && r.Top == perchRect.Top && x >= r.Left && x <= r.Right;
            if (!ok) { perch = IntPtr.Zero; Start(Fall(0)); airborne = true; }
        }

        void MaybeNoticeCursor(Point c)
        {
            if (!chaseEnabled || quiet || airborne || posture == Posture.Lying || now < chaseReadyAt) return;
            if (cursorSpeed > 1200 * dpi && Math.Abs(c.X - x) < 300 * scale && Math.Abs(c.Y - y) < 250 * scale)
            {
                chaseReadyAt = now + 45;
                if (rng.NextDouble() < 0.4) Start(Chase(6));
            }
        }

        // ------------------------------------------------------------ deciding what to do

        IEnumerator Choose()
        {
            if (quiet) return Nap(600);
            if (Native.IdleSeconds() > 180) return Nap(120);

            int roll = rng.Next(100);
            if (posture == Posture.Sitting)
            {
                if (roll < 30) return Rest(Range(4, 10));
                if (roll < 45) return Nap(Range(40, 120));
            }
            if (roll < 28) return Wander(false);
            if (roll < 36) return Wander(true);
            if (roll < 50) return Stand(Range(3, 8));
            if (roll < 66) return Rest(Range(6, 18));
            if (roll < 74) return Nap(Range(40, 150));
            if (roll < 81) return Stretch();
            if (roll < 88) return PlayPaws();
            if (roll < 97 && climbEnabled) return Explore();
            if (chaseEnabled && now >= chaseReadyAt) { chaseReadyAt = now + 90; return Chase(6); }
            return Wander(false);
        }

        float Range(float a, float b) { return a + (float)rng.NextDouble() * (b - a); }

        float MinX { get { return (perch == IntPtr.Zero ? area.Left : Math.Max(area.Left, perchRect.Left)) + (perch == IntPtr.Zero ? 90 * scale : 45 * scale); } }
        float MaxX { get { return (perch == IntPtr.Zero ? area.Right : Math.Min(area.Right, perchRect.Right)) - (perch == IntPtr.Zero ? 90 * scale : 45 * scale); } }

        float ClampX(float v)
        {
            float lo = MinX, hi = MaxX;
            if (hi < lo) return (lo + hi) / 2;
            return Math.Max(lo, Math.Min(hi, v));
        }

        void Show(Anim a, int f) { anim = a; frame = f; }

        // ------------------------------------------------------------ building blocks

        IEnumerator Hold(Anim a, int f, float seconds)
        {
            double end = now + seconds;
            Show(a, f);
            while (now < end) yield return null;
        }

        IEnumerator Frames(Anim a, float each, params int[] order)
        {
            foreach (int f in order) yield return Hold(a, f, each);
        }

        // Always return to a neutral standing pose before doing something else.
        IEnumerator GetUp()
        {
            if (posture == Posture.Lying)
            {
                yield return Frames(Anim.LieDown, 0.18f, 2, 1, 0);
                posture = Posture.Standing;
                yield return Stretch();
            }
            else if (posture == Posture.Sitting)
            {
                yield return Frames(Anim.Sit, 0.11f, 3, 2, 1, 0);
                posture = Posture.Standing;
            }
            Show(Anim.Idle, 0);
        }

        IEnumerator SitDown()
        {
            if (posture == Posture.Sitting) yield break;
            yield return GetUp();
            yield return Frames(Anim.Sit, 0.11f, 0, 1, 2, 3, 4);
            posture = Posture.Sitting;
        }

        // idle with an occasional blink; only the eyes change
        IEnumerator Stand(float seconds)
        {
            yield return GetUp();
            double end = now + seconds, blink = now + Range(1.5f, 4);
            while (now < end)
            {
                Show(Anim.Idle, now >= blink ? 1 : 0);
                if (now >= blink + 0.14) blink = now + Range(2, 5);
                yield return null;
            }
        }

        IEnumerator Rest(float seconds)
        {
            yield return SitDown();
            if (rng.Next(2) == 0) facing = Cursor.Position.X >= x ? 1 : -1;
            yield return Hold(Anim.Sit, 4, seconds);
        }

        // move along the current surface to targetX
        IEnumerator MoveTo(float targetX, bool run)
        {
            yield return GetUp();
            targetX = ClampX(targetX);
            if (Math.Abs(targetX - x) < 12 * scale) yield break;
            facing = targetX > x ? 1 : -1;
            float top = (run ? 300f : 70f) * scale;
            float speed = top * 0.4f, phase = 0;
            while ((targetX - x) * facing > 1)
            {
                speed = Math.Min(top, speed + top * 2.5f * dt);
                x += facing * Math.Min(speed * dt, Math.Abs(targetX - x));
                // the feet advance with the distance covered, so they do not skate
                phase += speed * dt / ((run ? 24f : 8f) * scale);
                Show(run ? Anim.Run : Anim.Walk, ((int)phase) % 8);
                yield return null;
            }
            Show(Anim.Idle, 0);
        }

        IEnumerator Wander(bool run)
        {
            float target = Range(MinX, Math.Max(MinX + 1, MaxX));
            yield return MoveTo(target, run);
            yield return Stand(Range(0.6f, 2f));
        }

        // jump in an arc; lift = extra height above the higher end point
        IEnumerator Jump(float tx, float ty, float lift, IntPtr landOn, Native.RECT landRect)
        {
            yield return GetUp();
            facing = tx >= x ? 1 : -1;
            yield return Hold(Anim.Jump, 0, 0.16f);
            yield return Hold(Anim.Jump, 1, 0.12f);
            float x0 = x, y0 = y;
            float apex = Math.Min(y0, ty) - lift;
            float g = 2200f * scale;
            float up = (float)Math.Sqrt(2 * Math.Max(1, y0 - apex) / g);
            float down = (float)Math.Sqrt(2 * Math.Max(1, ty - apex) / g);
            float total = up + down, t = 0;
            airborne = true;
            perch = IntPtr.Zero;
            while (t < total)
            {
                t = Math.Min(total, t + dt);
                float p = t / total;
                x = x0 + (tx - x0) * p;
                y = apex + 0.5f * g * Sq(t - up);
                Show(Anim.Jump, p < 0.3f ? 2 : (p < 0.65f ? 3 : 4));
                yield return null;
            }
            x = tx; y = ty;
            perch = landOn; perchRect = landRect;
            airborne = false;
            yield return Frames(Anim.Jump, 0.13f, 5, 6, 7);
            Show(Anim.Idle, 0);
        }

        IEnumerator Fall(float vx)
        {
            airborne = true;
            posture = Posture.Standing;
            perch = IntPtr.Zero;
            float vy = 0;
            while (y < area.Bottom)
            {
                vy = Math.Min(1600f * scale, vy + 2200f * scale * dt);
                y += vy * dt;
                x = Math.Max(area.Left + 60 * scale, Math.Min(area.Right - 60 * scale, x + vx * dt));
                Show(Anim.Jump, 4);
                yield return null;
            }
            y = area.Bottom;
            airborne = false;
            yield return Frames(Anim.Jump, 0.14f, 5, 6, 7);
            Show(Anim.Idle, 0);
        }

        IEnumerator JumpDown()
        {
            if (perch == IntPtr.Zero) yield break;
            float tx = Math.Max(area.Left + 90 * scale, Math.Min(area.Right - 90 * scale, x + facing * 150 * scale));
            yield return Jump(tx, area.Bottom, 40 * scale, IntPtr.Zero, new Native.RECT());
        }

        // jump up onto the title bar of an open window, look around, come back down
        IEnumerator Explore()
        {
            if (perch != IntPtr.Zero) { yield return JumpDown(); yield break; }
            IntPtr win; Native.RECT r; float landX;
            if (!FindPerch(out win, out r, out landX)) { yield return Wander(false); yield break; }

            float side = landX > x ? -1 : 1;
            yield return MoveTo(landX + side * 130 * scale, false);
            Native.RECT fresh;
            if (!Native.IsWindowVisible(win) || !Native.FrameRect(win, out fresh) || fresh.Top != r.Top) yield break;
            yield return Jump(landX, r.Top, 60 * scale, win, r);
            if (perch == IntPtr.Zero) yield break;
            yield return Wander(false);
            if (rng.Next(3) == 0) yield return Nap(Range(30, 80));
            else yield return Rest(Range(6, 20));
            yield return JumpDown();
        }

        bool FindPerch(out IntPtr win, out Native.RECT rect, out float landX)
        {
            List<IntPtr> found = new List<IntPtr>();
            List<Native.RECT> rects = new List<Native.RECT>();
            List<float> spots = new List<float>();
            List<Native.RECT> above = new List<Native.RECT>();   // windows higher in z-order
            Rectangle wa = area;
            IntPtr me = Handle;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                Native.RECT r;
                if (h == me || !Native.IsWindowVisible(h) || Native.IsIconic(h) || Native.IsCloaked(h)) return true;
                if (!Native.FrameRect(h, out r)) return true;
                if ((Native.GetWindowLong(h, Native.GWL_EXSTYLE) & Native.WS_EX_TRANSPARENT) != 0) return true;
                bool tall = r.Top - wa.Top > 140 * scale && wa.Bottom - r.Top > 100 * scale;
                if (tall && r.Right - r.Left > 300 && Native.GetWindowTextLength(h) > 0)
                {
                    float lo = Math.Max(r.Left, wa.Left) + 80 * scale;
                    float hi = Math.Min(r.Right, wa.Right) - 80 * scale;
                    if (hi > lo)
                    {
                        float sx = Range(lo, hi);
                        bool covered = false;
                        foreach (Native.RECT a in above)
                            if (sx >= a.Left && sx <= a.Right && r.Top >= a.Top && r.Top <= a.Bottom) covered = true;
                        if (!covered) { found.Add(h); rects.Add(r); spots.Add(sx); }
                    }
                }
                above.Add(r);
                return true;
            }, IntPtr.Zero);

            win = IntPtr.Zero; rect = new Native.RECT(); landX = 0;
            if (found.Count == 0) return false;
            int i = rng.Next(found.Count);
            win = found[i]; rect = rects[i]; landX = spots[i];
            return true;
        }

        IEnumerator Nap(float seconds)
        {
            if (posture != Posture.Lying)
            {
                // usually curl up near an end of the taskbar
                if (perch == IntPtr.Zero && rng.Next(3) > 0)
                    yield return MoveTo(rng.Next(4) == 0 ? area.Left + 130 * scale : area.Right - Range(130, 320) * scale, false);
                yield return SitDown();
                yield return Frames(Anim.LieDown, 0.3f, 0, 1, 2);
                posture = Posture.Lying;
            }
            double end = now + seconds, nextZ = now + 1.5;
            while (now < end || Native.IdleSeconds() > 180)
            {
                Show(Anim.Sleep, 0);
                breath = (float)Math.Round((Math.Sin(now * 1.9) + 1) * 1.0);   // 0..2 px
                if (now >= nextZ) { Emit(false); nextZ = now + 1.6; }
                yield return null;
            }
            breath = 0;
            yield return GetUp();
        }

        IEnumerator Stretch()
        {
            if (posture != Posture.Standing) yield return GetUp();
            yield return Frames(Anim.Stretch, 0.2f, 0, 1, 2);
            yield return Hold(Anim.Stretch, 3, 0.8f);
            yield return Hold(Anim.Stretch, 4, 0.5f);
            yield return Frames(Anim.Stretch, 0.18f, 3, 2, 1, 0);
            Show(Anim.Idle, 0);
        }

        IEnumerator PlayPaws()
        {
            yield return GetUp();
            yield return Hold(Anim.Crouch, 0, 0.25f);
            if (rng.Next(2) == 0)
                for (int i = 0; i < 3; i++) yield return Frames(Anim.Play, 0.17f, 1, 2, 3, 2);
            else
                for (int i = 0; i < 4; i++) yield return Frames(Anim.Bat, 0.13f, 0, 1, 2, 1);
            yield return Hold(Anim.Crouch, 0, 0.25f);
            Show(Anim.Idle, 0);
        }

        IEnumerator Chase(float seconds)
        {
            yield return GetUp();
            yield return JumpDown();
            double end = now + seconds;
            while (now < end)
            {
                Point c = Cursor.Position;
                float dx = c.X - x;
                if (Math.Abs(dx) > 110 * scale && Math.Abs(ClampX(c.X) - x) > 20 * scale)
                {
                    // run toward the cursor, re-aiming every frame
                    float phase = 0;
                    while (now < end && Math.Abs(Cursor.Position.X - x) > 80 * scale)
                    {
                        float goal = ClampX(Cursor.Position.X);
                        if (Math.Abs(goal - x) < 6 * scale) break;
                        facing = goal > x ? 1 : -1;
                        float step = Math.Min(Math.Abs(goal - x), 320 * scale * dt);
                        x += facing * step;
                        phase += step / (24 * scale);
                        Show(Anim.Run, ((int)phase) % 8);
                        yield return null;
                    }
                    Show(Anim.Idle, 0);
                }
                else
                {
                    facing = dx >= 0 ? 1 : -1;
                    float height = y - c.Y;
                    if (height > 110 * scale && height < 450 * scale)
                    {
                        // wiggle, then pounce at it
                        double w = now + 0.5;
                        while (now < w) { Show(Anim.Jump, 0); wiggle = (int)(now * 14) % 2 == 0 ? 2 : -2; yield return null; }
                        wiggle = 0;
                        yield return Jump(ClampX(Cursor.Position.X), area.Bottom,
                            Math.Max(40 * scale, y - Cursor.Position.Y - 60 * scale), IntPtr.Zero, new Native.RECT());
                    }
                    else yield return Frames(Anim.Bat, 0.12f, 0, 1, 2, 1);
                    yield return Hold(Anim.Idle, 0, 0.3f);
                }
                yield return null;
            }
            yield return Rest(Range(3, 7));
        }

        IEnumerator ComeHere()
        {
            yield return GetUp();
            yield return JumpDown();
            yield return MoveTo(Cursor.Position.X, true);
            yield return Rest(8);
        }

        // ------------------------------------------------------------ clicking and dragging

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { pressed = true; dragging = false; pressAt = Cursor.Position; Capture = true; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!pressed) return;
            Point c = Cursor.Position;
            if (!dragging && Math.Abs(c.X - pressAt.X) + Math.Abs(c.Y - pressAt.Y) > 8 * dpi)
            {
                dragging = true;
                routines.Clear();
                wiggle = 0; breath = 0;
                perch = IntPtr.Zero; airborne = true; posture = Posture.Standing;
            }
            if (dragging)
            {
                x = c.X; y = c.Y + 80 * scale;      // held by the scruff
                Show(Anim.Jump, 2);
                Render();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { OpenMenu(); return; }
            if (e.Button != MouseButtons.Left || !pressed) return;
            pressed = false; Capture = false;
            if (dragging)
            {
                dragging = false;
                area = Screen.FromPoint(Cursor.Position).WorkingArea;
                y = Math.Min(y, area.Bottom);
                Start(Fall(0));
            }
            else if (!airborne) React();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && dragging) { dragging = false; pressed = false; Start(Fall(0)); }
        }

        void React()
        {
            quickClicks = now - lastClickAt < 0.8 ? quickClicks + 1 : 1;
            lastClickAt = now;

            if (posture == Posture.Lying) { Start(GetUp()); return; }       // wakes up and stretches
            if (quickClicks >= 4) { quickClicks = 0; Start(RunAway()); return; }
            for (int i = 0; i < 3; i++) Emit(true);
            int roll = rng.Next(3);
            if (roll == 0) Start(Purr());
            else if (roll == 1) Start(PlayPaws());
            else Start(Hop());
        }

        IEnumerator Purr()
        {
            yield return SitDown();
            for (int i = 0; i < 4; i++) { Emit(true); yield return Hold(Anim.Sit, 4, 0.45f); }
        }

        IEnumerator Hop()
        {
            yield return GetUp();
            yield return Jump(x, y, 90 * scale, perch, perchRect);
        }

        IEnumerator RunAway()
        {
            yield return GetUp();
            yield return JumpDown();
            float mid = area.Left + area.Width / 2f;
            yield return MoveTo(Cursor.Position.X > mid ? area.Left : area.Right, true);
            yield return Rest(10);
        }

        // ------------------------------------------------------------ drawing

        void Emit(bool heart)
        {
            Particle p = new Particle();
            p.Heart = heart;
            p.X = AX + facing * Range(30, 60);
            p.Y = PAD + (posture == Posture.Lying ? 75 : 25) + Range(-8, 8);
            particles.Add(p);
        }

        void UpdateParticles()
        {
            for (int i = particles.Count - 1; i >= 0; i--)
            {
                Particle p = particles[i];
                p.Age += dt;
                p.Y -= 28 * dt;
                p.X += (float)Math.Sin(p.Age * 4) * 10 * dt;
                if (p.Age > 2) particles.RemoveAt(i);
            }
        }

        void Render()
        {
            int left = (int)Math.Round(x + (wiggle - AX) * scale);
            int top = (int)Math.Round(y - (BASE + PAD) * scale);
            string key = left + "," + top + "," + (int)anim + "," + frame + "," + facing + "," + breath;
            if (particles.Count == 0 && key == lastRenderKey) return;   // nothing changed: no CPU spent
            lastRenderKey = key;

            using (Graphics g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.Transparent);
                Bitmap s = sprites[(int)anim][frame][facing > 0 ? 0 : 1];
                int feet = (int)Math.Round((BASE + PAD) * scale);
                int h = s.Height + (int)breath;
                int sy = feet - (int)Math.Round(BASE * scale * h / (double)s.Height);
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(s, new Rectangle(0, sy, s.Width, h));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (Particle p in particles) DrawParticle(g, p);
            }
            Push(left, top);
        }

        void DrawParticle(Graphics g, Particle p)
        {
            int alpha = (int)(255 * Math.Max(0, Math.Min(1, 2 - p.Age)));
            float px = p.X * scale, py = p.Y * scale, u = 6 * scale;
            using (GraphicsPath path = new GraphicsPath())
            {
                if (p.Heart)
                {
                    path.AddBezier(px, py + u, px - 2 * u, py - u * 0.3f, px - u * 0.7f, py - u * 1.6f, px, py - u * 0.4f);
                    path.AddBezier(px, py - u * 0.4f, px + u * 0.7f, py - u * 1.6f, px + 2 * u, py - u * 0.3f, px, py + u);
                }
                else
                {
                    path.AddLines(new PointF[] { new PointF(px - u, py - u), new PointF(px + u, py - u),
                                                 new PointF(px - u, py + u), new PointF(px + u, py + u) });
                }
                using (Pen outline = new Pen(Color.FromArgb(alpha, 40, 30, 40), 3.5f * scale))
                using (Pen white = new Pen(Color.FromArgb(alpha, 255, 255, 255), 1.6f * scale))
                using (SolidBrush pink = new SolidBrush(Color.FromArgb(alpha, 240, 100, 130)))
                {
                    g.DrawPath(outline, path);
                    if (p.Heart) g.FillPath(pink, path); else g.DrawPath(white, path);
                }
            }
        }

        void Push(int left, int top)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr bmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                bmp = canvas.GetHbitmap(Color.FromArgb(0));
                old = Native.SelectObject(mem, bmp);
                Native.SIZE sz = new Native.SIZE(canvas.Width, canvas.Height);
                Native.POINT src = new Native.POINT(0, 0);
                Native.POINT dst = new Native.POINT(left, top);
                Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION();
                blend.SourceConstantAlpha = 255;
                blend.AlphaFormat = 1;
                Native.UpdateLayeredWindow(Handle, screen, ref dst, ref sz, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                if (bmp != IntPtr.Zero) { Native.SelectObject(mem, old); Native.DeleteObject(bmp); }
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ------------------------------------------------------------ not getting in the way

        bool FullscreenAppActive()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero || h == Handle || h == Native.GetShellWindow()) return false;
            StringBuilder cls = new StringBuilder(64);
            Native.GetClassName(h, cls, cls.Capacity);
            string n = cls.ToString();
            if (n == "WorkerW" || n == "Progman" || n == "Shell_TrayWnd") return false;
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r)) return false;
            Screen s = Screen.FromHandle(h);
            if (s.DeviceName != Screen.FromPoint(new Point((int)x, (int)y - 5)).DeviceName) return false;
            Rectangle b = s.Bounds;
            bool covers = r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
            // an ordinary maximized window has a title bar and must not count
            bool captioned = (Native.GetWindowLong(h, Native.GWL_STYLE) & Native.WS_CAPTION) == Native.WS_CAPTION;
            return covers && !captioned;
        }

        void ApplyVisibility()
        {
            bool show = !hiddenByUser && !hiddenByFullscreen;
            Native.ShowWindow(Handle, show ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE);
            lastRenderKey = "";
        }

        void SetHidden(bool value) { hiddenByUser = value; ApplyVisibility(); }

        // ------------------------------------------------------------ menu and settings

        ToolStripMenuItem Item(string text, EventHandler onClick)
        {
            ToolStripMenuItem i = new ToolStripMenuItem(text);
            i.Click += onClick;
            return i;
        }

        ToolStripMenuItem Toggle(string text, bool value, Action<bool> set)
        {
            ToolStripMenuItem i = new ToolStripMenuItem(text);
            i.Checked = value;
            i.CheckOnClick = true;
            i.CheckedChanged += delegate { set(i.Checked); };
            return i;
        }

        void Command(IEnumerator r)
        {
            SetHidden(false);
            if (!airborne && !dragging) Start(r);
        }

        void BuildMenu()
        {
            menu = new ContextMenuStrip();
            menu.Items.Add(Item("Come here", delegate { Command(ComeHere()); }));
            menu.Items.Add(Item("Chase my mouse", delegate { Command(Chase(15)); }));
            menu.Items.Add(Item("Play", delegate { Command(PlayPaws()); }));
            menu.Items.Add(Item("Stretch", delegate { Command(Stretch()); }));
            menu.Items.Add(Item("Climb a window", delegate { Command(Explore()); }));
            menu.Items.Add(Item("Take a nap", delegate { Command(Nap(180)); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Toggle("Chase mouse on its own", chaseEnabled, delegate(bool v) { chaseEnabled = v; SaveSettings(); }));
            menu.Items.Add(Toggle("Climb windows on its own", climbEnabled, delegate(bool v) { climbEnabled = v; SaveSettings(); }));
            menu.Items.Add(Toggle("Do not disturb (clicks pass through)", quiet, delegate(bool v) { SetQuiet(v); }));

            ToolStripMenuItem sizes = new ToolStripMenuItem("Size");
            string[] names = { "Small", "Medium", "Large" };
            float[] values = { 0.6f, 0.8f, 1.0f };
            for (int i = 0; i < 3; i++)
            {
                float v = values[i];
                sizes.DropDownItems.Add(Item(names[i], delegate { size = v; BuildSprites(); SaveSettings(); }));
            }
            menu.Items.Add(sizes);
            menu.Items.Add(Toggle("Start with Windows", AutoStart(), SetAutoStart));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Item("Hide / show", delegate { SetHidden(!hiddenByUser); }));
            menu.Items.Add(Item("Exit", delegate { Close(); }));
            menu.Opened += delegate { menuOpen = true; };
            menu.Closed += delegate { menuOpen = false; };
        }

        void OpenMenu()
        {
            Native.SetForegroundWindow(Handle);     // lets the menu close when you click elsewhere
            menu.Show(Cursor.Position);
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        bool AutoStart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue("TaskbarCat") != null;
        }

        void SetAutoStart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("TaskbarCat", "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue("TaskbarCat", false);
            }
        }

        string SettingsPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaskbarCat.txt"); }
        }

        // "do not disturb" is deliberately not remembered, so the cat is always clickable after a restart
        void LoadSettings()
        {
            try
            {
                string[] v = File.ReadAllText(SettingsPath).Split(';');
                chaseEnabled = v[0] == "1";
                climbEnabled = v[1] == "1";
                size = Math.Max(0.6f, Math.Min(1f, int.Parse(v[2]) / 100f));
            }
            catch (Exception) { }
        }

        void SaveSettings()
        {
            try
            {
                File.WriteAllText(SettingsPath, (chaseEnabled ? "1" : "0") + ";" + (climbEnabled ? "1" : "0")
                    + ";" + (int)Math.Round(size * 100));
            }
            catch (Exception) { }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosed(e);
        }
    }

    static class Native
    {
        public const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8,
                         WS_EX_NOACTIVATE = 0x08000000, WS_EX_TRANSPARENT = 0x20;
        public const int GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_CAPTION = 0x00C00000;
        public const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
        public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
        public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        public struct LASTINPUTINFO { public uint cbSize, dwTime; }

        public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dcDst,
            ref POINT dst, ref SIZE size, IntPtr dcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
        [DllImport("user32.dll", CharSet = CharSet.Auto)] public static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

        // visible frame of a window (without the invisible resize border)
        public static bool FrameRect(IntPtr h, out RECT r)
        {
            if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0) return true;
            return GetWindowRect(h, out r);
        }

        public static bool IsCloaked(IntPtr h)
        {
            int v;
            return DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0;
        }

        public static double IdleSeconds()
        {
            LASTINPUTINFO i = new LASTINPUTINFO();
            i.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref i)) return 0;
            return unchecked((uint)Environment.TickCount - i.dwTime) / 1000.0;
        }
    }
}
