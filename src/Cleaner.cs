// Очистка диска C — оконное приложение, которое удаляет временные файлы и кэш.
// Собирается встроенным в Windows компилятором: запустите src\build.ps1
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Очистка диска C")]
[assembly: AssemblyDescription("Удаляет временные файлы и кэш на диске C")]
[assembly: AssemblyProduct("Очистка диска C")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace DiskCleaner
{
    // Что именно чистить: папка, маска файлов, заходить ли в подпапки, минимальный возраст файлов.
    class Target
    {
        public readonly string Dir;
        public readonly string Pattern;
        public readonly bool Recurse;
        public readonly double MinAgeHours;

        public Target(string dir, string pattern, bool recurse, double minAgeHours)
        {
            Dir = dir; Pattern = pattern; Recurse = recurse; MinAgeHours = minAgeHours;
        }

        public static Target Folder(string dir) { return new Target(dir, "*", true, 0); }
        public static Target Folder(string dir, double minAgeHours) { return new Target(dir, "*", true, minAgeHours); }
        public static Target Files(string dir, string pattern) { return new Target(dir, pattern, false, 0); }
    }

    class CleanResult
    {
        public long Freed;
        public int Deleted;
        public int Skipped;
    }

    class Category
    {
        public string Name;
        public string Description;
        public bool DefaultOn;
        public bool NeedsAdmin;
        public bool IsRecycleBin;
        public bool IsBrowsers;
        public string StopService;
        public Func<List<Target>> Targets = delegate { return new List<Target>(); };

        public long Size = -1;
        public CheckBox Check;
        public Label SizeLabel;
    }

    static class Junk
    {
        static readonly CultureInfo Ru = new CultureInfo("ru-RU");

        public static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.0", Ru) + " ГБ";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0", Ru) + " МБ";
            if (bytes >= 1L << 10) return (bytes / 1024.0).ToString("0", Ru) + " КБ";
            return bytes + " Б";
        }

        public static long FreeSpace()
        {
            try { return new DriveInfo("C").AvailableFreeSpace; } catch { return 0; }
        }

        // ---------- Защита: эти папки целиком не чистятся никогда ----------

        static readonly HashSet<string> ProtectedDirs = BuildProtected();

        static HashSet<string> BuildProtected()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Environment.SpecialFolder[] folders =
            {
                Environment.SpecialFolder.Windows, Environment.SpecialFolder.System, Environment.SpecialFolder.SystemX86,
                Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic
            };
            foreach (var f in folders)
            {
                string p = Environment.GetFolderPath(f);
                if (!string.IsNullOrEmpty(p)) set.Add(Norm(p));
            }
            try { foreach (var d in DriveInfo.GetDrives()) set.Add(Norm(d.Name)); } catch { }
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                var parent = Directory.GetParent(profile);
                if (parent != null) set.Add(Norm(parent.FullName));
            }
            return set;
        }

        static string Norm(string p)
        {
            try { p = Path.GetFullPath(p); } catch { }
            return p.TrimEnd('\\');
        }

        public static bool IsProtected(string dir)
        {
            if (string.IsNullOrEmpty(dir) || dir.Length < 4) return true;
            return ProtectedDirs.Contains(Norm(dir));
        }

        static bool IsLink(FileSystemInfo i)
        {
            return (i.Attributes & FileAttributes.ReparsePoint) != 0;
        }

        // ---------- Поиск файлов ----------

        // Обходит папку, не заходя по ссылкам/junction (чтобы не удалить что-то за пределами папки).
        public static List<FileInfo> FindFiles(Target t, Func<bool> stop)
        {
            var result = new List<FileInfo>();
            if (string.IsNullOrEmpty(t.Dir) || !Directory.Exists(t.Dir)) return result;
            DirectoryInfo root;
            try
            {
                root = new DirectoryInfo(t.Dir);
                if (IsLink(root)) return result;
            }
            catch { return result; }
            if (t.Pattern == "*" && t.Recurse && IsProtected(root.FullName)) return result;

            DateTime cutoff = DateTime.Now.AddHours(-t.MinAgeHours);
            var stack = new Stack<DirectoryInfo>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                if (stop()) break;
                var dir = stack.Pop();
                FileInfo[] files;
                try { files = dir.GetFiles(t.Pattern); } catch { files = new FileInfo[0]; }
                foreach (var f in files)
                {
                    try
                    {
                        // Файл считается старым, только если он и создан, и изменён раньше порога.
                        if (t.MinAgeHours <= 0 || (f.LastWriteTime < cutoff && f.CreationTime < cutoff))
                            result.Add(f);
                    }
                    catch { }
                }
                if (!t.Recurse) continue;
                DirectoryInfo[] subs;
                try { subs = dir.GetDirectories(); } catch { subs = new DirectoryInfo[0]; }
                foreach (var s in subs)
                {
                    try { if (!IsLink(s)) stack.Push(s); } catch { }
                }
            }
            return result;
        }

        public static long Measure(Category c, Func<bool> stop)
        {
            if (c.IsRecycleBin) return RecycleBinSize();
            long total = 0;
            foreach (var t in c.Targets())
            {
                if (stop()) break;
                foreach (var f in FindFiles(t, stop))
                {
                    try { total += f.Length; } catch { }
                }
            }
            return total;
        }

        // ---------- Удаление ----------

        public static CleanResult Clean(Category c, Func<bool> stop)
        {
            var r = new CleanResult();
            if (c.IsRecycleBin)
            {
                long before = RecycleBinSize();
                try { SHEmptyRecycleBin(IntPtr.Zero, "C:\\", 0x7); } catch { }
                long after = RecycleBinSize();
                r.Freed = Math.Max(0, before - after);
                if (after > 0) r.Skipped++;
                return r;
            }

            ServiceController svc = null;
            bool restart = false;
            if (c.StopService != null)
            {
                try
                {
                    svc = new ServiceController(c.StopService);
                    if (svc.Status == ServiceControllerStatus.Running)
                    {
                        svc.Stop();
                        svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                        restart = true;
                    }
                }
                catch { }
            }
            try
            {
                foreach (var t in c.Targets())
                {
                    if (stop()) break;
                    CleanTarget(t, r, stop);
                }
            }
            finally
            {
                if (restart) { try { svc.Start(); } catch { } }
                if (svc != null) svc.Dispose();
            }
            return r;
        }

        public static void CleanTarget(Target t, CleanResult r, Func<bool> stop)
        {
            foreach (var f in FindFiles(t, stop))
            {
                if (stop()) return;
                long len = 0;
                try { len = f.Length; } catch { }
                try
                {
                    if ((f.Attributes & FileAttributes.ReadOnly) != 0)
                        f.Attributes = f.Attributes & ~FileAttributes.ReadOnly;
                    f.Delete();
                    r.Freed += len;
                    r.Deleted++;
                }
                catch { r.Skipped++; }   // файл занят программой — пропускаем
            }
            if (t.Recurse && t.Pattern == "*") RemoveEmptyFolders(t, stop);
        }

        // Удаляет пустые подпапки (саму корневую папку не трогает).
        static void RemoveEmptyFolders(Target t, Func<bool> stop)
        {
            DirectoryInfo root;
            try
            {
                root = new DirectoryInfo(t.Dir);
                if (!root.Exists || IsLink(root) || IsProtected(root.FullName)) return;
            }
            catch { return; }

            var all = new List<DirectoryInfo>();
            var stack = new Stack<DirectoryInfo>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                DirectoryInfo[] subs;
                try { subs = dir.GetDirectories(); } catch { continue; }
                foreach (var s in subs)
                {
                    try
                    {
                        if (IsLink(s)) continue;
                        all.Add(s);
                        stack.Push(s);
                    }
                    catch { }
                }
            }
            all.Sort(delegate(DirectoryInfo a, DirectoryInfo b) { return b.FullName.Length.CompareTo(a.FullName.Length); });
            DateTime cutoff = DateTime.Now.AddHours(-t.MinAgeHours);
            foreach (var d in all)
            {
                if (stop()) return;
                try
                {
                    d.Refresh();
                    if (t.MinAgeHours > 0 && d.CreationTime >= cutoff) continue;
                    d.Delete();   // без recursive: удалится только если папка пустая
                }
                catch { }
            }
        }

        // ---------- Корзина ----------

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct RecycleInfo32 { public int cbSize; public long Size; public long Items; }

        [StructLayout(LayoutKind.Sequential)]
        struct RecycleInfo64 { public int cbSize; public long Size; public long Items; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
        static extern int QueryRecycle32(string root, ref RecycleInfo32 info);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
        static extern int QueryRecycle64(string root, ref RecycleInfo64 info);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHEmptyRecycleBinW")]
        static extern int SHEmptyRecycleBin(IntPtr hwnd, string root, uint flags);

        public static long RecycleBinSize()
        {
            try
            {
                if (IntPtr.Size == 8)
                {
                    var i = new RecycleInfo64();
                    i.cbSize = Marshal.SizeOf(typeof(RecycleInfo64));
                    if (QueryRecycle64("C:\\", ref i) == 0) return i.Size;
                }
                else
                {
                    var i = new RecycleInfo32();
                    i.cbSize = Marshal.SizeOf(typeof(RecycleInfo32));
                    if (QueryRecycle32("C:\\", ref i) == 0) return i.Size;
                }
            }
            catch { }
            return 0;
        }

        public static bool BrowsersRunning()
        {
            string[] names = { "chrome", "msedge", "firefox", "browser", "opera", "brave", "vivaldi" };
            foreach (var n in names)
            {
                try
                {
                    var ps = Process.GetProcessesByName(n);
                    bool any = ps.Length > 0;
                    foreach (var p in ps) p.Dispose();
                    if (any) return true;
                }
                catch { }
            }
            return false;
        }

        // ---------- Категории ----------

        static string P(string a, string b) { return Path.Combine(a, b); }

        static List<Target> L(params Target[] t) { return new List<Target>(t); }

        static List<string> SubDirs(string dir)
        {
            var list = new List<string>();
            try
            {
                if (!Directory.Exists(dir)) return list;
                foreach (var d in new DirectoryInfo(dir).GetDirectories())
                    if (!IsLink(d)) list.Add(d.FullName);
            }
            catch { }
            return list;
        }

        static readonly string[] CacheNames =
        {
            "Cache", "Code Cache", "GPUCache", "ShaderCache", "GrShaderCache", "GraphiteDawnCache",
            "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "CachedData", "CachedExtensionVSIXs"
        };

        // Ищет папки кэша в программах на движке Chromium/Electron (браузеры, Discord, VS Code...).
        static List<Target> ChromiumCaches(IEnumerable<string> bases)
        {
            var result = new List<Target>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in bases)
            {
                if (!Directory.Exists(b)) continue;
                var candidates = new List<string> { b };
                candidates.AddRange(SubDirs(b));
                foreach (var c in candidates)
                    foreach (var n in CacheNames)
                    {
                        string p = P(c, n);
                        if (Directory.Exists(p) && seen.Add(p)) result.Add(Target.Folder(p));
                    }
            }
            return result;
        }

        public static List<Category> BuildCategories()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string temp = Path.GetTempPath();

            var list = new List<Category>();

            list.Add(new Category
            {
                Name = "Временные файлы",
                Description = "Папка TEMP — файлы старше суток",
                DefaultOn = true,
                Targets = () => L(Target.Folder(temp, 24))
            });

            list.Add(new Category
            {
                Name = "Временные файлы Windows",
                Description = "Папка C:\\Windows\\Temp — файлы старше суток",
                DefaultOn = true,
                NeedsAdmin = true,
                Targets = () => L(Target.Folder(P(win, "Temp"), 24))
            });

            list.Add(new Category
            {
                Name = "Кэш браузеров",
                Description = "Chrome, Edge, Яндекс, Opera, Firefox. Пароли, история и вкладки остаются",
                DefaultOn = true,
                IsBrowsers = true,
                Targets = () =>
                {
                    var t = ChromiumCaches(new[]
                    {
                        P(local, @"Google\Chrome\User Data"), P(local, @"Microsoft\Edge\User Data"),
                        P(local, @"Yandex\YandexBrowser\User Data"), P(local, @"BraveSoftware\Brave-Browser\User Data"),
                        P(local, @"Vivaldi\User Data"), P(local, @"Chromium\User Data"),
                        P(local, @"Opera Software\Opera Stable"), P(local, @"Opera Software\Opera GX Stable")
                    });
                    foreach (var prof in SubDirs(P(local, @"Mozilla\Firefox\Profiles")))
                    {
                        t.Add(Target.Folder(P(prof, "cache2")));
                        t.Add(Target.Folder(P(prof, "startupCache")));
                    }
                    return t;
                }
            });

            list.Add(new Category
            {
                Name = "Кэш программ",
                Description = "Discord, VS Code, Cursor, Slack, Teams, Notion, Obsidian",
                DefaultOn = true,
                Targets = () => ChromiumCaches(new[]
                {
                    P(roaming, "discord"), P(roaming, "Code"), P(roaming, "Cursor"), P(roaming, "Slack"),
                    P(roaming, @"Microsoft\Teams"), P(roaming, "Notion"), P(roaming, "obsidian")
                })
            });

            list.Add(new Category
            {
                Name = "Кэш обновлений Windows",
                Description = "Файлы уже установленных обновлений",
                DefaultOn = true,
                NeedsAdmin = true,
                StopService = "wuauserv",
                Targets = () => L(Target.Folder(P(win, @"SoftwareDistribution\Download")))
            });

            list.Add(new Category
            {
                Name = "Отчёты об ошибках и дампы памяти",
                Description = "Отчёты о сбоях программ и Windows",
                DefaultOn = true,
                Targets = () => L(
                    Target.Folder(P(common, @"Microsoft\Windows\WER\ReportArchive")),
                    Target.Folder(P(common, @"Microsoft\Windows\WER\ReportQueue")),
                    Target.Folder(P(common, @"Microsoft\Windows\WER\Temp")),
                    Target.Folder(P(local, @"Microsoft\Windows\WER")),
                    Target.Folder(P(local, "CrashDumps")),
                    Target.Folder(P(win, "Minidump")),
                    Target.Files(win, "MEMORY.DMP"),
                    new Target(P(win, "LiveKernelReports"), "*.dmp", true, 0))
            });

            list.Add(new Category
            {
                Name = "Кэш эскизов",
                Description = "Миниатюры картинок в проводнике, Windows создаст их заново",
                DefaultOn = true,
                Targets = () => L(Target.Files(P(local, @"Microsoft\Windows\Explorer"), "thumbcache_*.db"))
            });

            list.Add(new Category
            {
                Name = "Старые журналы Windows",
                Description = "Журналы установки обновлений старше недели",
                DefaultOn = true,
                NeedsAdmin = true,
                Targets = () => L(
                    new Target(P(win, @"Logs\CBS"), "*", false, 168),
                    new Target(P(win, @"Logs\DISM"), "*", false, 168))
            });

            list.Add(new Category
            {
                Name = "Кэш шейдеров видеокарты",
                Description = "Игры создадут его заново при первом запуске",
                DefaultOn = false,
                Targets = () => L(
                    Target.Folder(P(local, "D3DSCache")),
                    Target.Folder(P(local, @"NVIDIA\DXCache")),
                    Target.Folder(P(local, @"NVIDIA\GLCache")),
                    Target.Folder(P(profile, @"AppData\LocalLow\NVIDIA\PerDriverVersion\DXCache")),
                    Target.Folder(P(local, @"AMD\DxCache")),
                    Target.Folder(P(local, @"AMD\DxcCache")),
                    Target.Folder(P(local, @"AMD\GLCache")),
                    Target.Folder(P(local, @"AMD\VkCache")))
            });

            list.Add(new Category
            {
                Name = "Кэш для программистов",
                Description = "npm, pip, Yarn, NuGet — пакеты скачаются снова, если понадобятся",
                DefaultOn = false,
                Targets = () => L(
                    Target.Folder(P(local, "npm-cache")),
                    Target.Folder(P(local, @"pip\cache")),
                    Target.Folder(P(local, @"Yarn\Cache")),
                    Target.Folder(P(local, @"NuGet\v3-cache")))
            });

            list.Add(new Category
            {
                Name = "Корзина",
                Description = "Файлы из корзины удалятся навсегда",
                DefaultOn = false,
                IsRecycleBin = true
            });

            return list;
        }
    }

    // Полоска (заполненность диска / прогресс).
    class PillBar : Control
    {
        double fraction;
        Color bar = Color.FromArgb(37, 99, 235);
        Color track = Color.FromArgb(226, 232, 240);
        public bool Rounded = true;

        public PillBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            TabStop = false;
        }

        public double Fraction
        {
            get { return fraction; }
            set { fraction = Math.Max(0, Math.Min(1, value)); Invalidate(); }
        }

        public Color BarColor { get { return bar; } set { bar = value; Invalidate(); } }
        public Color Track { get { return track; } set { track = value; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            Fill(g, r, track);
            if (fraction > 0)
            {
                float w = (float)(r.Width * fraction);
                if (Rounded) w = Math.Max(w, r.Height);
                Fill(g, new RectangleF(0, 0, Math.Min(w, r.Width), r.Height), bar);
            }
        }

        void Fill(Graphics g, RectangleF r, Color c)
        {
            using (var b = new SolidBrush(c))
            {
                if (!Rounded || r.Width < r.Height || r.Height < 2)
                {
                    g.FillRectangle(b, r);
                    return;
                }
                using (var p = new GraphicsPath())
                {
                    float d = r.Height;
                    p.AddArc(r.X, r.Y, d, d, 90, 180);
                    p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
                    p.CloseFigure();
                    g.FillPath(b, p);
                }
            }
        }
    }

    // Панель со списком, которая не прокручивается сама, когда фокус переходит на галочку.
    class NoJumpPanel : Panel
    {
        protected override Point ScrollToControl(Control activeControl)
        {
            return DisplayRectangle.Location;
        }
    }

    class MainForm : Form
    {
        static readonly Color Accent = Color.FromArgb(37, 99, 235);
        static readonly Color AccentHover = Color.FromArgb(29, 78, 216);
        static readonly Color AccentDown = Color.FromArgb(30, 64, 175);
        static readonly Color Ink = Color.FromArgb(15, 23, 42);
        static readonly Color Muted = Color.FromArgb(100, 116, 139);
        static readonly Color Line = Color.FromArgb(226, 232, 240);
        static readonly Color Soft = Color.FromArgb(248, 250, 252);
        static readonly Color Good = Color.FromArgb(22, 163, 74);
        static readonly Color Warn = Color.FromArgb(217, 119, 6);
        static readonly Color Bad = Color.FromArgb(220, 38, 38);

        readonly List<Category> cats = Junk.BuildCategories();
        readonly bool isAdmin = Junk.IsAdmin();

        Label lblDiskFree, lblStatus, lblHint;
        PillBar diskBar, progress;
        Button btnScan, btnClean;

        volatile bool stop;
        bool busy, closeWhenDone, scanned;

#if TESTHOOKS
        public string ScreenshotPath;
#endif

        public MainForm()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Очистка диска C";
            Font = new Font("Segoe UI", 9.75F);
            BackColor = Color.White;
            ForeColor = Ink;
            ClientSize = new Size(760, 780);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // Порядок важен: сначала то, что заполняет середину, потом края.
            Controls.Add(BuildList());
            Controls.Add(BuildFooter());
            Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Line });
            Controls.Add(BuildDisk());
            Controls.Add(BuildHeader());

            ResumeLayout(false);
            PerformLayout();

            float k = CurrentAutoScaleDimensions.Width / 96F;
            MinimumSize = new Size((int)(620 * k), (int)(520 * k));
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var wa = Screen.FromControl(this).WorkingArea;
            if (Height > wa.Height - 20) Height = wa.Height - 20;
            if (Width > wa.Width - 20) Width = wa.Width - 20;
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RefreshDisk();
            StartScan();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy)
            {
                // Дожидаемся, пока текущая операция аккуратно остановится (например, вернётся служба обновлений).
                e.Cancel = true;
                closeWhenDone = true;
                stop = true;
                lblStatus.Text = "Завершаю…";
                return;
            }
            base.OnFormClosing(e);
        }

        // ---------- Интерфейс ----------

        Control BuildHeader()
        {
            var p = new Panel { Dock = DockStyle.Top, Height = 78, BackColor = Accent };
            var title = new Label
            {
                Text = "Очистка диска C",
                AutoSize = true,
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 16F),
                Location = new Point(20, 10)
            };
            var sub = new Label
            {
                Text = "Удаляет временные файлы и кэш. Документы, фото и пароли не трогаются.",
                AutoSize = true,
                ForeColor = Color.FromArgb(219, 234, 254),
                Location = new Point(23, 47)
            };
            p.Controls.Add(title);
            p.Controls.Add(sub);
            return p;
        }

        Control BuildDisk()
        {
            var t = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 2,
                RowCount = 2,
                Padding = new Padding(20, 14, 20, 16),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.White
            };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var name = new Label
            {
                Text = "Локальный диск (C:)",
                AutoSize = true,
                Font = new Font("Segoe UI Semibold", 10.5F),
                Margin = new Padding(0, 0, 0, 8),
                Anchor = AnchorStyles.Left
            };
            lblDiskFree = new Label { AutoSize = true, ForeColor = Muted, Margin = new Padding(0, 0, 0, 8), Anchor = AnchorStyles.Right };
            diskBar = new PillBar { Height = 10, Dock = DockStyle.Fill, Margin = new Padding(0) };

            t.Controls.Add(name, 0, 0);
            t.Controls.Add(lblDiskFree, 1, 0);
            t.Controls.Add(diskBar, 0, 1);
            t.SetColumnSpan(diskBar, 2);
            return t;
        }

        Control BuildList()
        {
            var scroll = new NoJumpPanel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White, Padding = new Padding(8, 4, 8, 4) };
            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = cats.Count,
                Margin = new Padding(0)
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < cats.Count; i++)
            {
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                table.Controls.Add(BuildRow(cats[i]), 0, i);
            }
            scroll.Controls.Add(table);
            return scroll;
        }

        Control BuildRow(Category c)
        {
            var row = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 2,
                Padding = new Padding(12, 9, 12, 10),
                Margin = new Padding(0),
                Cursor = Cursors.Hand
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            bool allowed = isAdmin || !c.NeedsAdmin;
            c.Check = new CheckBox
            {
                Text = c.Name,
                AutoSize = true,
                Checked = c.DefaultOn && allowed,
                Enabled = allowed,
                Font = new Font("Segoe UI Semibold", 10.5F),
                Margin = new Padding(0),
                Cursor = Cursors.Hand
            };
            var desc = new Label
            {
                Text = allowed ? c.Description : "Нужны права администратора",
                AutoSize = true,
                ForeColor = Muted,
                Margin = new Padding(20, 1, 0, 0)
            };
            c.SizeLabel = new Label
            {
                Text = "",
                AutoSize = true,
                Font = new Font("Segoe UI Semibold", 10.5F),
                ForeColor = Muted,
                Anchor = AnchorStyles.Right,
                Margin = new Padding(12, 0, 0, 0)
            };

            row.Controls.Add(c.Check, 0, 0);
            row.Controls.Add(desc, 0, 1);
            row.Controls.Add(c.SizeLabel, 1, 0);
            row.SetRowSpan(c.SizeLabel, 2);

            EventHandler toggle = delegate { if (c.Check.Enabled) c.Check.Checked = !c.Check.Checked; };
            desc.Click += toggle;
            row.Click += toggle;
            c.SizeLabel.Click += toggle;
            c.Check.CheckedChanged += delegate { UpdateSummary(); };
            row.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(Line))
                    e.Graphics.DrawLine(pen, row.Padding.Left, row.Height - 1, row.Width - row.Padding.Right, row.Height - 1);
            };
            return row;
        }

        Control BuildFooter()
        {
            var p = new Panel { Dock = DockStyle.Bottom, Height = 78, BackColor = Soft };
            var t = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                Padding = new Padding(20, 0, 20, 0),
                BackColor = Soft
            };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var texts = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0),
                BackColor = Soft
            };
            lblStatus = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 10.5F), Margin = new Padding(0, 0, 0, 2), Text = "Ищу мусор…" };
            lblHint = new Label { AutoSize = true, ForeColor = Muted, Margin = new Padding(0), Text = "" };
            texts.Controls.Add(lblStatus);
            texts.Controls.Add(lblHint);

            btnScan = MakeButton("Анализ", false);
            btnClean = MakeButton("Очистить", true);
            btnScan.Click += delegate { StartScan(); };
            btnClean.Click += delegate { StartClean(); };

            t.Controls.Add(texts, 0, 0);
            t.Controls.Add(btnScan, 1, 0);
            t.Controls.Add(btnClean, 2, 0);

            progress = new PillBar { Dock = DockStyle.Top, Height = 4, Rounded = false, Track = Soft };
            p.Controls.Add(t);
            p.Controls.Add(progress);
            p.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Line });
            return p;
        }

        Button MakeButton(string text, bool primary)
        {
            var b = new Button
            {
                Text = text,
                Size = new Size(primary ? 150 : 120, 40),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI Semibold", 10F),
                Margin = new Padding(10, 0, 0, 0),
                Anchor = AnchorStyles.None,
                UseVisualStyleBackColor = false
            };
            if (primary)
            {
                b.BackColor = Accent;
                b.ForeColor = Color.White;
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = AccentHover;
                b.FlatAppearance.MouseDownBackColor = AccentDown;
            }
            else
            {
                b.BackColor = Color.White;
                b.ForeColor = Ink;
                b.FlatAppearance.BorderColor = Line;
                b.FlatAppearance.BorderSize = 1;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(241, 245, 249);
                b.FlatAppearance.MouseDownBackColor = Line;
            }
            return b;
        }

        // ---------- Логика ----------

        void Ui(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        void SetEnabled(bool on)
        {
            btnScan.Enabled = on;
            btnClean.Enabled = on;
            foreach (var c in cats) c.Check.Enabled = on && (isAdmin || !c.NeedsAdmin);
            Cursor = on ? Cursors.Default : Cursors.AppStarting;
        }

        void RunWorker(Action work, Action done)
        {
            busy = true;
            stop = false;
            SetEnabled(false);
            progress.Fraction = 0;
            var th = new Thread(delegate()
            {
                Exception error = null;
                try { work(); } catch (Exception ex) { error = ex; }
                Ui(delegate
                {
                    busy = false;
                    progress.Fraction = 0;
                    SetEnabled(true);
                    if (closeWhenDone) { Close(); return; }
                    if (error != null)
                        MessageBox.Show(this, "Ошибка: " + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    done();
                });
            });
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }

        void RefreshDisk()
        {
            try
            {
                var d = new DriveInfo("C");
                long free = d.AvailableFreeSpace, total = d.TotalSize;
                double used = total > 0 ? 1.0 - free / (double)total : 0;
                lblDiskFree.Text = "Свободно " + Junk.FormatSize(free) + " из " + Junk.FormatSize(total);
                diskBar.Fraction = used;
                diskBar.BarColor = used > 0.9 ? Bad : used > 0.75 ? Warn : Accent;
            }
            catch { lblDiskFree.Text = ""; }
        }

        long SelectedSize()
        {
            return cats.Where(c => c.Check.Checked && c.Check.Enabled && c.Size > 0).Sum(c => c.Size);
        }

        void UpdateSummary()
        {
            if (busy || !scanned) return;
            lblHint.Text = "Выбрано для очистки: " + Junk.FormatSize(SelectedSize());
            UpdateCleanButton();
        }

        void UpdateCleanButton()
        {
            btnClean.Enabled = !busy && SelectedSize() > 0;
        }

        void ShowSize(Category c)
        {
            if (c.Size > 0) { c.SizeLabel.Text = Junk.FormatSize(c.Size); c.SizeLabel.ForeColor = Ink; }
            else { c.SizeLabel.Text = "Пусто"; c.SizeLabel.ForeColor = Muted; }
        }

        void StartScan()
        {
            if (busy) return;
            lblStatus.ForeColor = Ink;
            lblStatus.Text = "Ищу мусор…";
            lblHint.Text = "Это займёт несколько секунд";
            foreach (var c in cats)
            {
                c.SizeLabel.ForeColor = Muted;
                c.SizeLabel.Text = (isAdmin || !c.NeedsAdmin) ? "…" : "—";
            }
            long total = 0;
            RunWorker(delegate
            {
                for (int i = 0; i < cats.Count && !stop; i++)
                {
                    var c = cats[i];
                    int n = i;
                    if (!isAdmin && c.NeedsAdmin) { c.Size = 0; continue; }
                    Ui(delegate { c.SizeLabel.Text = "Поиск…"; progress.Fraction = n / (double)cats.Count; });
                    long size = Junk.Measure(c, () => stop);
                    c.Size = size;
                    total += size;
                    Ui(delegate { ShowSize(c); });
                }
            }, delegate
            {
                scanned = true;
                lblStatus.ForeColor = Ink;
                lblStatus.Text = "Найдено мусора: " + Junk.FormatSize(total);
                UpdateSummary();
                RefreshDisk();
#if TESTHOOKS
                if (ScreenshotPath != null)
                {
                    BeginInvoke((Action)delegate
                    {
                        using (var bmp = new Bitmap(Width, Height))
                        {
                            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                            bmp.Save(ScreenshotPath, ImageFormat.Png);
                        }
                        Close();
                    });
                }
#endif
            });
        }

        void StartClean()
        {
            if (busy) return;
            var sel = cats.Where(c => c.Check.Checked && c.Check.Enabled).ToList();
            if (sel.Count == 0)
            {
                MessageBox.Show(this, "Отметьте галочками, что нужно очистить.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            long expected = sel.Sum(c => Math.Max(0, c.Size));
            var sb = new StringBuilder();
            sb.AppendLine("Будет удалено примерно " + Junk.FormatSize(expected) + ":");
            sb.AppendLine();
            foreach (var c in sel) sb.AppendLine("•  " + c.Name + " — " + Junk.FormatSize(Math.Max(0, c.Size)));
            if (sel.Any(c => c.IsRecycleBin))
            {
                sb.AppendLine();
                sb.AppendLine("Файлы из корзины удалятся навсегда.");
            }
            if (sel.Any(c => c.IsBrowsers) && Junk.BrowsersRunning())
            {
                sb.AppendLine();
                sb.AppendLine("Сейчас запущен браузер — часть его кэша не удалится. Для полной очистки закройте браузер.");
            }
            sb.AppendLine();
            sb.Append("Продолжить?");
            if (MessageBox.Show(this, sb.ToString(), "Подтверждение", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            long freed = 0;
            int skipped = 0;
            lblStatus.ForeColor = Ink;
            lblStatus.Text = "Очищаю…";
            lblHint.Text = "Не закрывайте программу";
            RunWorker(delegate
            {
                for (int i = 0; i < sel.Count && !stop; i++)
                {
                    var c = sel[i];
                    int n = i;
                    Ui(delegate { c.SizeLabel.ForeColor = Muted; c.SizeLabel.Text = "Очистка…"; progress.Fraction = n / (double)sel.Count; });
                    var r = Junk.Clean(c, () => stop);
                    freed += r.Freed;
                    skipped += r.Skipped;
                    c.Size = Math.Max(0, c.Size - r.Freed);
                    Ui(delegate
                    {
                        if (r.Freed > 0) { c.SizeLabel.Text = "✓ " + Junk.FormatSize(r.Freed); c.SizeLabel.ForeColor = Good; }
                        else if (r.Skipped > 0) { c.SizeLabel.Text = "Занято"; c.SizeLabel.ForeColor = Warn; }
                        else { c.SizeLabel.Text = "Пусто"; c.SizeLabel.ForeColor = Muted; }
                    });
                }
            }, delegate
            {
                RefreshDisk();
                UpdateCleanButton();
                lblStatus.ForeColor = Good;
                lblStatus.Text = "Готово! Освобождено " + Junk.FormatSize(freed);
                lblHint.Text = skipped > 0 ? "Часть файлов занята программами и пропущена" : "Всё выбранное очищено";
                string msg = "Освобождено " + Junk.FormatSize(freed) + ".";
                if (skipped > 0)
                    msg += "\n\nНекоторые файлы сейчас открыты в программах, поэтому их пропустили. Это нормально.";
                MessageBox.Show(this, msg, "Готово", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                MessageBox.Show("Ошибка: " + e.Exception.Message, "Очистка диска C", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

#if TESTHOOKS
            if (args.Length >= 2 && args[0] == "--report")
            {
                var sb = new StringBuilder();
                long total = 0;
                foreach (var c in Junk.BuildCategories())
                {
                    var sw = Stopwatch.StartNew();
                    long s = Junk.Measure(c, () => false);
                    total += s;
                    sb.AppendLine(string.Format("{0,-36}{1,12}   {2,6} мс   папок: {3}", c.Name, Junk.FormatSize(s), sw.ElapsedMilliseconds, c.Targets().Count));
                }
                sb.AppendLine("ИТОГО: " + Junk.FormatSize(total));
                File.WriteAllText(args[1], sb.ToString(), Encoding.UTF8);
                return;
            }
            if (args.Length >= 4 && args[0] == "--testclean")
            {
                var r = new CleanResult();
                Junk.CleanTarget(Target.Folder(args[1], double.Parse(args[2], CultureInfo.InvariantCulture)), r, () => false);
                File.WriteAllText(args[3], string.Format("freed={0} deleted={1} skipped={2}", r.Freed, r.Deleted, r.Skipped));
                return;
            }
            if (args.Length >= 3 && args[0] == "--isprotected")
            {
                File.WriteAllText(args[2], Junk.IsProtected(args[1]) ? "protected" : "not protected");
                return;
            }
            if (args.Length >= 2 && args[0] == "--screenshot")
            {
                var f = new MainForm();
                f.ScreenshotPath = args[1];
                Application.Run(f);
                return;
            }
#endif
            Application.Run(new MainForm());
        }
    }
}
