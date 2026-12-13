using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Media.Control;
using Windows.Storage.Streams;
using WinForms = System.Windows.Forms;

namespace NowPlaying
{
    public partial class MainWindow : Window
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "NowPlaying";
        const string PlayGeo = "M8 5v14l11-7z";
        const string PauseGeo = "M7 5h4v14H7zM13 5h4v14h-4z";

        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        static readonly IEasingFunction EaseIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        GlobalSystemMediaTransportControlsSessionManager _mgr;
        readonly DispatcherTimer _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        readonly DispatcherTimer _tickTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        readonly Stopwatch _sinceFetch = Stopwatch.StartNew();
        WinForms.NotifyIcon _tray;
        ContextMenu _menu;
        MenuItem _miStartup, _miTop, _miRemote;

        bool _busy, _playing, _idle = true, _hasArt, _quitting, _armed, _hiding, _eqOn;
        string _key;
        int _artRetry;
        double _pos, _dur;
        DateTime _idleSince = DateTime.Now;
        bool _fullscreen, _seeking, _trackHover;

        public MainWindow(bool startInTray)
        {
            InitializeComponent();
            RestorePlacement();
            Closing += (_, __) => SavePlacement();
            LocationChanged += (_, __) => _placementDirty = true;
            SizeChanged += (_, __) => _placementDirty = true;
            Resources["Accent"] = new SolidColorBrush(AccentColor);
            _armed = startInTray;           // démarré caché : on s'ouvrira dès que la musique démarre

            SetupTray();
            SetupRemote();
            SetupBackground();
            SourceInitialized += (_, __) => ApplyWindowStyle();
            Stage.SizeChanged += (_, __) => Relayout();
            Info.SizeChanged += (_, __) => Relayout();
            StateChanged += (_, __) => OnStateChanged();
            IsVisibleChanged += (_, __) => { if (IsVisible) PlayEntrance(); };
            KeyDown += OnKey;
            Closing += (s, e) => { if (!_quitting) { e.Cancel = true; HideToTray(); } };

            _pollTimer.Tick += async (_, __) => await Refresh();
            _tickTimer.Tick += (_, __) => TickProgress();
            Loaded += (_, __) => Relayout();
            _ = Init();
        }

        async Task Init()
        {
            try { _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
            catch { }
            await Refresh();
            _pollTimer.Start();
            _tickTimer.Start();
        }

        // ================== Lecture des infos média de Windows ==================

        async Task Refresh()
        {
            if (_busy || _mgr == null) return;
            _busy = true;
            try
            {
                var s = _mgr.GetCurrentSession();
                if (s == null) { SetIdle(); return; }

                var p = await s.TryGetMediaPropertiesAsync();
                var pb = s.GetPlaybackInfo();
                var tl = s.GetTimelineProperties();
                if (p == null || (string.IsNullOrWhiteSpace(p.Title) && string.IsNullOrWhiteSpace(p.Artist))) { SetIdle(); return; }

                bool playing = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                double dur = (tl.EndTime - tl.StartTime).TotalSeconds;
                double pos = tl.Position.TotalSeconds;
                if (playing && tl.LastUpdatedTime.Year > 2000)
                    pos += (DateTimeOffset.Now - tl.LastUpdatedTime).TotalSeconds;
                if (dur > 0 && pos > dur) pos = dur;
                if (pos < 0) pos = 0;

                _idle = false;
                _dur = dur;
                if (!_seeking && (DateTime.Now >= _seekHoldUntil || Math.Abs(pos - CurrentPos()) < 1.5))
                {
                    _pos = pos; _sinceFetch.Restart();
                    _seekHoldUntil = DateTime.MinValue;
                }
                SetPlaying(playing);
                _rApp = AppLabel(s.SourceAppUserModelId);
                AppName.Text = _rApp.ToUpperInvariant();
                var ctl = pb?.Controls;
                _rShuffle = ctl?.IsShuffleEnabled == true ? pb.IsShuffleActive ?? false : null;
                _rRepeat = ctl?.IsRepeatEnabled == true ? (int)(pb.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None) : null;
                SetDimmed(false);

                string key = $"{p.Title}|{p.Artist}|{p.AlbumTitle}";
                if (key != _key)
                {
                    bool first = _key == null;
                    _key = key; _hasArt = false; _artRetry = 0;
                    ShowTrack(p.Title, p.Artist, p.AlbumTitle, first);
                    var img = await LoadThumb(p.Thumbnail) ?? await LoadWebArt(p.Title, p.Artist);
                    if (key == _key)
                    {
                        if (img != null) { SetArt(img); _ = UpgradeArt(key, img, p.Title, p.Artist); }
                        else ClearArt();
                    }
                }
                else if (!_hasArt && _artRetry < 3)
                {
                    _artRetry++;
                    var img = await LoadThumb(p.Thumbnail);
                    if (img != null && key == _key) { SetArt(img); _ = UpgradeArt(key, img, p.Title, p.Artist); }
                }

                HandleAutoOpen(playing);
            }
            catch (Exception ex) { Log(ex); }
            finally { _busy = false; }
        }

        static string AppLabel(string id)
        {
            id ??= "";
            if (Regex.IsMatch(id, "apple|itunes", RegexOptions.IgnoreCase)) return "Apple Musique";
            if (Regex.IsMatch(id, "deezer", RegexOptions.IgnoreCase)) return "Deezer";
            if (Regex.IsMatch(id, "spotify", RegexOptions.IgnoreCase)) return "Spotify";
            if (Regex.IsMatch(id, "chrome|msedge|firefox|brave|opera", RegexOptions.IgnoreCase)) return "Navigateur";
            if (Regex.IsMatch(id, "ZuneMusic|MediaPlayer", RegexOptions.IgnoreCase)) return "Lecteur multimédia";
            if (Regex.IsMatch(id, "vlc", RegexOptions.IgnoreCase)) return "VLC";
            if (id.Length == 0) return "Musique";
            // Appli du Store : « Editeur.Nom_xxxx!App » -> « Nom » ; programme classique : « nom.exe » -> « nom »
            string name = id.Contains('!') ? id.Substring(0, id.IndexOf('!')) : id;
            if (name.Contains('_')) name = name.Substring(0, name.IndexOf('_'));
            name = Regex.Replace(name.Replace('\\', '/').Split('/')[^1], @"\.exe$", "", RegexOptions.IgnoreCase);
            if (name.Contains('.')) name = name.Substring(name.LastIndexOf('.') + 1);
            return name.Length > 0 ? name : "Musique";
        }

        void SetIdle()
        {
            if (!_idle) { _idle = true; _idleSince = DateTime.Now; }
            SetPlaying(false);
            AppName.Text = "EN ATTENTE";
            SetDimmed(true);
            HandleAutoOpen(false);
            _stoppedSince = DateTime.MinValue;   // plus rien en lecture : on se rouvrira dès le prochain titre
        }

        bool? _dimmed;
        void SetDimmed(bool dim)
        {
            if (_dimmed == dim) return;
            _dimmed = dim;
            var a = new DoubleAnimation(dim ? .45 : 1, TimeSpan.FromMilliseconds(400)) { EasingFunction = EaseOut };
            CoverHost.BeginAnimation(OpacityProperty, a);
            Track.BeginAnimation(OpacityProperty, a);
            Controls.BeginAnimation(OpacityProperty, a);
            Controls.IsHitTestVisible = !dim; Track.IsHitTestVisible = !dim;
        }

        // Ouvre la fenêtre toute seule quand la musique démarre (si elle était cachée près de l'horloge).
        // On ne se rouvre pas pour une simple pause de quelques secondes, seulement quand la musique
        // (re)démarre après un arrêt, une fermeture de l'appli de musique, ou une pause de plus de 20 s.
        DateTime _stoppedSince = DateTime.MinValue;
        bool _wasPlaying;

        void HandleAutoOpen(bool playing)
        {
            if (playing && !_wasPlaying)
            {
                bool longStop = _stoppedSince == DateTime.MinValue || (DateTime.Now - _stoppedSince).TotalSeconds > 20;
                if (_armed && longStop && !IsVisible && !_hiding) ShowWindow(activate: false);
            }
            if (!playing && _wasPlaying) _stoppedSince = DateTime.Now;
            if (playing) _idleSince = DateTime.Now;
            _wasPlaying = playing;
        }

        void ShowTrack(string title, string artist, string album, bool first)
        {
            artist ??= ""; album ??= "";
            // Apple Musique envoie souvent « Artiste — Album » dans le champ artiste
            var parts = Regex.Split(artist, @"\s[—–-]\s");
            if (album.Length == 0 && parts.Length > 1) { artist = parts[0]; album = string.Join(" — ", parts, 1, parts.Length - 1); }
            string t = string.IsNullOrWhiteSpace(title) ? "Titre inconnu" : title;
            _rTitle = t; _rArtist = artist; _rAlbum = album;

            Title = t + (artist.Length > 0 ? " · " + artist : "");
            if (_tray != null) _tray.Text = Truncate(Title, 63);
            var hueColor = HueColor(HashHue((title ?? "") + artist));
            ApplyAccent(hueColor);
            SetPalette(HuePalette(hueColor));

            void Apply()
            {
                TitleText.Text = t;
                ArtistText.Text = artist;
                AlbumText.Text = album;
                AlbumPill.Visibility = album.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                var d = TimeSpan.FromMilliseconds(500);
                Meta.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = EaseOut });
                MetaT.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, d) { EasingFunction = EaseOut });
            }

            if (first) { Apply(); return; }
            // l'ancien titre glisse vers le haut et disparaît, puis le nouveau arrive
            var outD = TimeSpan.FromMilliseconds(160);
            var fade = new DoubleAnimation(0, outD) { EasingFunction = EaseIn };
            fade.Completed += (_, __) => Apply();
            MetaT.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, outD) { EasingFunction = EaseIn });
            Meta.BeginAnimation(OpacityProperty, fade);
            Pop(CoverScale, _playing ? 1 : .93);
        }

        static string Truncate(string s, int n) => s.Length <= n ? s : s.Substring(0, n - 1) + "…";

        void SetPlaying(bool playing)
        {
            if (playing == _playing && _eqOn == playing) return;
            bool changed = playing != _playing;
            _playing = playing;
            PlayIcon.Data = Geometry.Parse(playing ? PauseGeo : PlayGeo);
            if (changed)
            {
                var pop = new DoubleAnimation(.6, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .5 } };
                PlayIconScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                PlayIconScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            }
            var sc = new DoubleAnimation(playing ? 1 : .93, TimeSpan.FromMilliseconds(700)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .3 } };
            CoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, sc);
            CoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, sc);
            AnimateEq(playing);
        }

        static void Pop(ScaleTransform st, double to)
        {
            var a = new DoubleAnimation(to * .96, to, TimeSpan.FromMilliseconds(600)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .4 } };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }

        void AnimateEq(bool on)
        {
            if (on == _eqOn) return;
            _eqOn = on;
            int i = 0;
            int[] delays = { 0, 300, 600, 150 };
            foreach (var child in Eq.Children)
            {
                if (child is not Rectangle r) continue;
                var st = r.RenderTransform as ScaleTransform;
                if (st == null || st.IsFrozen) { st = new ScaleTransform(1, .3); r.RenderTransform = st; }
                if (on)
                {
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.3, 1, TimeSpan.FromMilliseconds(480))
                    {
                        AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                        BeginTime = TimeSpan.FromMilliseconds(-delays[i % 4]),
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    });
                }
                else
                {
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.3, TimeSpan.FromMilliseconds(300)));
                }
                i++;
            }
        }

        double CurrentPos()
        {
            double p = _pos + (_playing && !_seeking ? _sinceFetch.Elapsed.TotalSeconds : 0);
            return _dur > 0 ? Math.Min(p, _dur) : p;
        }

        void TickProgress()
        {
            if (_idle) return;
            double p = CurrentPos();
            double w = Track.ActualWidth;
            double fw = _dur > 0 ? w * p / _dur : 0;
            Fill.Width = fw <= 0 ? 0 : Math.Max(FillClip.ActualHeight, fw);
            Canvas.SetLeft(Thumb, Math.Clamp(fw, 0, w) - Thumb.Width / 2);
            Canvas.SetTop(Thumb, (Track.ActualHeight - Thumb.Height) / 2);
            string ps = Fmt(p), ds = _dur > 0 ? Fmt(_dur) : "";
            if (PosText.Text != ps) PosText.Text = ps;
            if (DurText.Text != ds) DurText.Text = ds;
        }

        static string Fmt(double s)
        {
            int t = (int)Math.Max(0, Math.Floor(s));
            return $"{t / 60}:{t % 60:00}";
        }

        // ================== Pochette ==================

        static async Task<BitmapSource> LoadThumb(IRandomAccessStreamReference r)
        {
            if (r == null) return null;
            try
            {
                using var st = await r.OpenReadAsync();
                using var ns = st.AsStreamForRead();
                using var ms = new MemoryStream();
                await ns.CopyToAsync(ms);
                return Decode(ms.ToArray());
            }
            catch { return null; }
        }

        // Pochette de secours (Apple Musique ne la transmet pas toujours à Windows) : recherche iTunes, gratuite et sans clé
        static async Task<BitmapSource> LoadWebArt(string title, string artist)
        {
            try
            {
                string a = Regex.Split(artist ?? "", @"\s[-—–]\s")[0];
                string term = $"{title} {a}".Trim();
                if (term.Length == 0) return null;
                string json = await Http.GetStringAsync("https://itunes.apple.com/search?entity=song&limit=1&term=" + Uri.EscapeDataString(term));
                using var doc = JsonDocument.Parse(json);
                var res = doc.RootElement.GetProperty("results");
                if (res.GetArrayLength() == 0) return null;
                string u = res[0].GetProperty("artworkUrl100").GetString()?.Replace("100x100", "800x800");
                if (string.IsNullOrEmpty(u)) return null;
                return Decode(await Http.GetByteArrayAsync(u));
            }
            catch { return null; }
        }

        // Clic sur la pochette : on redemande l'image, sans toucher au titre ni à la lecture
        bool _reloadingArt;

        async Task ReloadArt()
        {
            if (_reloadingArt || _idle || _key == null || _mgr == null) return;
            _reloadingArt = true;
            try
            {
                Pop(CoverScale, _playing ? 1 : .93);     // le clic est pris en compte
                string key = _key;
                var s = _mgr.GetCurrentSession();
                if (s == null) return;
                var p = await s.TryGetMediaPropertiesAsync();
                if (p == null || key != $"{p.Title}|{p.Artist}|{p.AlbumTitle}") return;

                var img = await LoadThumb(p.Thumbnail) ?? await LoadWebArt(p.Title, p.Artist);
                if (img != null && img.PixelWidth < 500)
                {
                    var big = await FindLargeArt(img, p.Title, p.Artist);
                    // recherche en échec : on ne remplace pas la même pochette, déjà en grand, par la vignette
                    if (big == null && _artImg != null && _artImg.PixelWidth > img.PixelWidth
                        && Gap(Signature(img), Signature(_artImg)) < 12) big = _artImg;
                    img = big ?? img;
                }
                if (img != null && key == _key) SetArt(img);
            }
            catch (Exception ex) { Log(ex); }
            finally { _reloadingArt = false; }
        }

        // Certaines applis (Deezer : 150 × 150) ne donnent à Windows qu'une vignette, floue une fois agrandie.
        // On l'affiche tout de suite, puis on la remplace dès qu'on a trouvé la même image en grand.
        async Task UpgradeArt(string key, BitmapSource small, string title, string artist)
        {
            if (small.PixelWidth >= 500) return;
            var big = await FindLargeArt(small, title, artist);
            if (big != null && key == _key) SetArt(big);
        }

        static async Task<BitmapSource> FindLargeArt(BitmapSource small, string title, string artist)
        {
            string a = Regex.Split(artist ?? "", @"\s[-—–]\s")[0];
            string term = Uri.EscapeDataString($"{title} {a}".Trim());
            if (term.Length == 0) return null;
            var wanted = Signature(small);

            // Deezer d'abord, puis iTunes si Deezer ne connaît pas cette pochette
            return await MatchArt(wanted, "https://api.deezer.com/search?limit=15&q=" + term, "data",
                       r => r.GetProperty("album").GetProperty("cover_medium").GetString(),
                       u => u.Replace("250x250", "1000x1000"))
                ?? await MatchArt(wanted, "https://itunes.apple.com/search?entity=song&limit=15&term=" + term, "results",
                       r => r.GetProperty("artworkUrl100").GetString(),
                       u => u.Replace("100x100", "1000x1000"));
        }

        // Un même titre existe souvent sur plusieurs albums : on ne garde que l'image identique à la vignette
        static async Task<BitmapSource> MatchArt(byte[] wanted, string searchUrl, string list,
            Func<JsonElement, string> preview, Func<string, string> large)
        {
            try
            {
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(searchUrl));
                var seen = new HashSet<string>();
                string best = null; double bestGap = 12;    // écart moyen toléré (sur 255) : recompression et redimensionnement
                foreach (var r in doc.RootElement.GetProperty(list).EnumerateArray())
                {
                    string u = preview(r);
                    if (string.IsNullOrEmpty(u) || !seen.Add(u)) continue;
                    var img = Decode(await Http.GetByteArrayAsync(u));
                    if (img == null) continue;
                    double gap = Gap(wanted, Signature(img));
                    if (gap < bestGap) { bestGap = gap; best = u; }
                    if (gap < 3 || seen.Count >= 8) break;
                }
                return best == null ? null : Decode(await Http.GetByteArrayAsync(large(best)));
            }
            catch { return null; }
        }

        // Résumé de l'image en 12 × 12 cases (couleur moyenne de chaque case), pour comparer deux pochettes
        static byte[] Signature(BitmapSource src)
        {
            const int N = 12;
            var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var px = new byte[w * h * 4];
            conv.CopyPixels(px, w * 4, 0);
            var sum = new long[N * N * 3];
            var count = new int[N * N];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int cell = y * N / h * N + x * N / w, i = (y * w + x) * 4;
                    for (int c = 0; c < 3; c++) sum[cell * 3 + c] += px[i + c];
                    count[cell]++;
                }
            var sig = new byte[N * N * 3];
            for (int i = 0; i < sig.Length; i++) sig[i] = (byte)(sum[i] / Math.Max(1, count[i / 3]));
            return sig;
        }

        static double Gap(byte[] a, byte[] b)
        {
            double total = 0;
            for (int i = 0; i < a.Length; i++) total += Math.Abs(a[i] - b[i]);
            return total / a.Length;
        }

        static BitmapSource Decode(byte[] b)
        {
            if (b == null || b.Length == 0) return null;
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = new MemoryStream(b);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch { return null; }
        }

        // Fondu enchaîné : l'ancienne pochette reste dessous pendant que la nouvelle apparaît
        void SetArt(BitmapSource img)
        {
            _hasArt = true;
            _artImg = img; _artVer++;
            var d = TimeSpan.FromMilliseconds(700);

            CoverPrevBrush.ImageSource = CoverBrush.ImageSource;
            CoverPrev.BeginAnimation(OpacityProperty, null);
            CoverPrev.Opacity = CoverArt.Opacity;
            CoverBrush.ImageSource = img;
            CoverArt.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = EaseOut });
            CoverPrev.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d) { BeginTime = d });

            BgPrev.Source = BgArt.Source;
            BgPrev.BeginAnimation(OpacityProperty, null);
            BgPrev.Opacity = BgArt.Opacity;
            BgArt.Source = img;
            BgArt.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(1200)));
            BgPrev.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(1200)) { BeginTime = TimeSpan.FromMilliseconds(600) });

            var c = AccentFrom(img);
            if (c.HasValue) ApplyAccent(c.Value);
            var pal = PaletteFrom(img);
            if (pal != null) SetPalette(pal);
        }

        void ClearArt()
        {
            _artImg = null; _artVer++;
            var d = TimeSpan.FromMilliseconds(500);
            CoverArt.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d));
            CoverPrev.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d));
            BgArt.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d));
            BgPrev.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d));
        }

        static Color? AccentFrom(BitmapSource src)
        {
            try
            {
                var small = new TransformedBitmap(src, new ScaleTransform(28.0 / src.PixelWidth, 28.0 / src.PixelHeight));
                var conv = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
                int w = conv.PixelWidth, h = conv.PixelHeight;
                var px = new byte[w * h * 4];
                conv.CopyPixels(px, w * 4, 0);
                double best = -1; Color? bc = null;
                for (int i = 0; i < px.Length; i += 4)
                {
                    byte b = px[i], g = px[i + 1], r = px[i + 2];
                    int mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
                    double score = (mx - mn) * (mx > 70 ? 1 : .15);
                    if (score > best) { best = score; bc = Color.FromRgb(r, g, b); }
                }
                return bc;
            }
            catch { return null; }
        }

        // Couleur d'ambiance animée : à chaque étape on publie un nouveau pinceau (les styles gèlent les pinceaux partagés)
        public static readonly DependencyProperty AccentColorProperty = DependencyProperty.Register(
            nameof(AccentColor), typeof(Color), typeof(MainWindow),
            new PropertyMetadata(Color.FromRgb(168, 85, 247), (d, e) =>
            {
                var w = (MainWindow)d;
                var b = new SolidColorBrush((Color)e.NewValue);
                b.Freeze();
                w.Resources["Accent"] = b;
                if (w.Topmost) w.PinBtn.Foreground = b;
            }));

        public Color AccentColor
        {
            get => (Color)GetValue(AccentColorProperty);
            set => SetValue(AccentColorProperty, value);
        }

        // ================== Fond vivant aux couleurs de la pochette ==================

        struct Swatch { public Color C; public double X, Y; }

        const int BlobCount = 4;
        readonly Ellipse[] _blobs = new Ellipse[BlobCount];
        readonly TranslateTransform[] _blobMove = new TranslateTransform[BlobCount];
        readonly ScaleTransform[] _blobScale = new ScaleTransform[BlobCount];
        readonly GradientStop[][] _blobStops = new GradientStop[BlobCount][];
        readonly Point[] _anchor = new Point[BlobCount];
        readonly Point[] _anchorTarget = new Point[BlobCount];
        double _t, _speed = 1;
        TimeSpan _lastFrame;

        void SetupBackground()
        {
            for (int i = 0; i < BlobCount; i++)
            {
                var stops = new[]
                {
                    new GradientStop(Color.FromArgb(0xD0, 168, 85, 247), 0),
                    new GradientStop(Color.FromArgb(0x60, 168, 85, 247), .45),
                    new GradientStop(Color.FromArgb(0x00, 168, 85, 247), 1),
                };
                _blobStops[i] = stops;
                _blobMove[i] = new TranslateTransform();
                _blobScale[i] = new ScaleTransform();
                var tg = new TransformGroup();
                tg.Children.Add(_blobScale[i]);
                tg.Children.Add(_blobMove[i]);
                _blobs[i] = new Ellipse
                {
                    Fill = new RadialGradientBrush(new GradientStopCollection(stops)),
                    RenderTransform = tg,
                    RenderTransformOrigin = new Point(.5, .5),
                };
                BlobLayer.Children.Add(_blobs[i]);
                _anchor[i] = _anchorTarget[i] = new Point(new[] { .2, .8, .3, .75 }[i], new[] { .2, .3, .8, .75 }[i]);
            }
            BlobLayer.SizeChanged += (_, __) => SizeBlobs();
            CompositionTarget.Rendering += OnFrame;
        }

        void SizeBlobs()
        {
            double d = Math.Max(BlobLayer.ActualWidth, BlobLayer.ActualHeight) * .95;
            foreach (var b in _blobs) { b.Width = d; b.Height = d; }
        }

        // Appelé à chaque image affichée : tout dérive lentement, et ralentit quand la musique est en pause
        void OnFrame(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            double dt = _lastFrame == TimeSpan.Zero ? 0 : Math.Min(.1, (now - _lastFrame).TotalSeconds);
            _lastFrame = now;
            if (!IsVisible || WindowState == WindowState.Minimized || dt <= 0) return;

            _speed += ((_playing ? 1 : .2) - _speed) * Math.Min(1, dt * 1.2);
            _t += dt * _speed;

            double w = BlobLayer.ActualWidth, h = BlobLayer.ActualHeight, d = _blobs[0].Width;
            if (double.IsNaN(d)) { SizeBlobs(); return; }
            for (int i = 0; i < BlobCount; i++)
            {
                // chaque halo glisse vers l'endroit où sa couleur se trouve sur la pochette
                double k = Math.Min(1, dt * .6);
                _anchor[i] = new Point(_anchor[i].X + (_anchorTarget[i].X - _anchor[i].X) * k,
                                       _anchor[i].Y + (_anchorTarget[i].Y - _anchor[i].Y) * k);
                double x = _anchor[i].X * w + w * .28 * Math.Sin(_t * (.16 + .05 * i) + i * 1.7);
                double y = _anchor[i].Y * h + h * .2 * Math.Cos(_t * (.12 + .04 * i) + i * 2.3);
                _blobMove[i].X = x - d / 2;
                _blobMove[i].Y = y - d / 2;
                double s = .75 + .2 * Math.Sin(_t * (.21 + .03 * i) + i);
                _blobScale[i].ScaleX = s;
                _blobScale[i].ScaleY = s * (.9 + .15 * Math.Cos(_t * .17 + i));
            }

            BgRot.Angle = 9 * Math.Sin(_t * .07);
            double bs = 1.6 + .12 * Math.Sin(_t * .09);
            BgScale.ScaleX = bs; BgScale.ScaleY = bs;
            BgMove.X = w * .05 * Math.Sin(_t * .05);
            BgMove.Y = h * .04 * Math.Cos(_t * .06);
        }

        void SetPalette(Swatch[] pal)
        {
            var d = TimeSpan.FromSeconds(1.6);
            for (int i = 0; i < BlobCount; i++)
            {
                var c = pal[i % pal.Length];
                _anchorTarget[i] = new Point(c.X, c.Y);
                byte[] alpha = { 0xD0, 0x60, 0x00 };
                for (int j = 0; j < 3; j++)
                    _blobStops[i][j].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WithAlpha(c.C, alpha[j]), d));
            }
        }

        // 4 couleurs dominantes de la pochette, avec l'endroit (moyen) où chacune apparaît
        static Swatch[] PaletteFrom(BitmapSource src)
        {
            try
            {
                const int N = 32;
                var small = new TransformedBitmap(src, new ScaleTransform((double)N / src.PixelWidth, (double)N / src.PixelHeight));
                var conv = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
                int w = conv.PixelWidth, h = conv.PixelHeight;
                var px = new byte[w * h * 4];
                conv.CopyPixels(px, w * 4, 0);

                const int Bins = 13;   // 12 teintes + 1 pour les gris
                var acc = new double[Bins, 6];   // poids, r, g, b, x, y
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = (y * w + x) * 4;
                        double b = px[i] / 255.0, g = px[i + 1] / 255.0, r = px[i + 2] / 255.0;
                        RgbToHsv(r, g, b, out double hue, out double sat, out double val);
                        int bin = sat < .2 || val < .15 ? 12 : (int)(hue / 30) % 12;
                        double wt = bin == 12 ? .15 : .1 + sat * val;
                        acc[bin, 0] += wt; acc[bin, 1] += r * wt; acc[bin, 2] += g * wt; acc[bin, 3] += b * wt;
                        acc[bin, 4] += (x + .5) / w * wt; acc[bin, 5] += (y + .5) / h * wt;
                    }

                var order = new int[Bins];
                for (int i = 0; i < Bins; i++) order[i] = i;
                Array.Sort(order, (a, b) => acc[b, 0].CompareTo(acc[a, 0]));

                var list = new System.Collections.Generic.List<Swatch>();
                foreach (int bin in order)
                {
                    if (acc[bin, 0] <= 0 || list.Count >= BlobCount) continue;
                    double wt = acc[bin, 0];
                    RgbToHsv(acc[bin, 1] / wt, acc[bin, 2] / wt, acc[bin, 3] / wt, out double hh, out double ss, out double vv);
                    // couleurs plus vives et jamais trop sombres pour bien rayonner
                    var c = HsvToColor(hh, Math.Min(1, ss * 1.25), Math.Clamp(vv * 1.2, .45, 1));
                    list.Add(new Swatch { C = c, X = acc[bin, 4] / wt, Y = acc[bin, 5] / wt });
                }
                if (list.Count == 0) return null;
                for (int i = 0; list.Count < BlobCount; i++)
                {
                    var b = list[i % list.Count];
                    list.Add(new Swatch { C = b.C, X = 1 - b.X, Y = 1 - b.Y });
                }
                return list.ToArray();
            }
            catch { return null; }
        }

        static Swatch[] HuePalette(Color c)
        {
            RgbToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out double h, out double s, out double v);
            return new[]
            {
                new Swatch { C = c, X = .2, Y = .25 },
                new Swatch { C = HsvToColor((h + 40) % 360, s, v), X = .8, Y = .3 },
                new Swatch { C = HsvToColor((h + 320) % 360, s, v * .8), X = .3, Y = .8 },
                new Swatch { C = HsvToColor((h + 180) % 360, s * .6, v * .7), X = .75, Y = .75 },
            };
        }

        static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
        {
            double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b)), d = mx - mn;
            v = mx; s = mx <= 0 ? 0 : d / mx;
            if (d <= 0) h = 0;
            else if (mx == r) h = 60 * (((g - b) / d) % 6);
            else if (mx == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }

        static Color HsvToColor(double h, double s, double v)
        {
            double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
            double r, g, b;
            if (h < 60) (r, g, b) = (c, x, 0);
            else if (h < 120) (r, g, b) = (x, c, 0);
            else if (h < 180) (r, g, b) = (0, c, x);
            else if (h < 240) (r, g, b) = (0, x, c);
            else if (h < 300) (r, g, b) = (x, 0, c);
            else (r, g, b) = (c, 0, x);
            return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
        }

        void ApplyAccent(Color c)
        {
            var d = TimeSpan.FromSeconds(1.2);
            BeginAnimation(AccentColorProperty, new ColorAnimation(c, d));
            CoverShadow.BeginAnimation(DropShadowEffect.ColorProperty, new ColorAnimation(c, d));
            PlayGlow.BeginAnimation(DropShadowEffect.ColorProperty, new ColorAnimation(c, d));
            ThumbGlow.BeginAnimation(DropShadowEffect.ColorProperty, new ColorAnimation(c, d));
            FillStop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WithAlpha(c, 0xB3), d));
            PhStop1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WithAlpha(c, 0xE6), d));
            PhStop2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WithAlpha(c, 0x40), d));
        }

        static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

        static int HashHue(string s)
        {
            uint h = 0;
            foreach (char ch in s) h = unchecked(h * 31 + ch);
            return (int)(h % 360);
        }

        static Color HueColor(int hue, double s = .7, double l = .55)
        {
            double k(double n) => (n + hue / 30.0) % 12;
            double a = s * Math.Min(l, 1 - l);
            double f(double n) => l - a * Math.Max(-1, Math.Min(k(n) - 3, Math.Min(9 - k(n), 1)));
            return Color.FromRgb((byte)Math.Round(255 * f(0)), (byte)Math.Round(255 * f(8)), (byte)Math.Round(255 * f(4)));
        }

        // ================== Commandes ==================

        async Task Cmd(string a)
        {
            try
            {
                var s = _mgr?.GetCurrentSession();
                if (s == null) return;
                switch (a)
                {
                    case "toggle":
                        SetPlaying(!_playing);   // réponse visuelle immédiate
                        await s.TryTogglePlayPauseAsync(); break;
                    case "next": await s.TrySkipNextAsync(); break;
                    case "prev": await s.TrySkipPreviousAsync(); break;
                }
            }
            catch { }
            await Task.Delay(300);
            await Refresh();
        }

        async void Toggle_Click(object sender, RoutedEventArgs e) => await Cmd("toggle");
        async void Next_Click(object sender, RoutedEventArgs e) => await Cmd("next");
        async void Prev_Click(object sender, RoutedEventArgs e) => await Cmd("prev");

        // ----- Barre de progression : survol, clic et glisser -----

        void Track_Enter(object sender, MouseEventArgs e) { _trackHover = true; AnimateTrack(true); }
        void Track_Leave(object sender, MouseEventArgs e) { _trackHover = false; if (!_seeking) AnimateTrack(false); }

        void AnimateTrack(bool on)
        {
            var d = TimeSpan.FromMilliseconds(180);
            var h = new DoubleAnimation(on ? 8 : 6, d) { EasingFunction = EaseOut };
            TrackBg.BeginAnimation(HeightProperty, h);
            FillClip.BeginAnimation(HeightProperty, h);
            Thumb.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, d));
            var s = new DoubleAnimation(on ? 1 : .4, d) { EasingFunction = EaseOut };
            ThumbScale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
            ThumbScale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
        }

        void Track_Down(object sender, MouseButtonEventArgs e)
        {
            if (_dur <= 0) return;
            _seeking = true;
            Track.CaptureMouse();
            SeekPreview(e.GetPosition(Track).X);
        }

        void Track_Move(object sender, MouseEventArgs e)
        {
            if (_seeking) SeekPreview(e.GetPosition(Track).X);
        }

        async void Track_Up(object sender, MouseButtonEventArgs e)
        {
            if (!_seeking) return;
            Track.ReleaseMouseCapture();
            double target = SeekPreview(e.GetPosition(Track).X);
            _seekHoldUntil = DateTime.Now.AddSeconds(2.5);   // le temps que l'appli de musique confirme la nouvelle position
            _seeking = false;
            if (!_trackHover) AnimateTrack(false);
            _pos = target; _sinceFetch.Restart();
            await SeekTo(target);
        }

        DateTime _seekHoldUntil;

        // Va à une position du titre :
        //  1) via Windows si l'appli le permet (Spotify, navigateurs…)
        //  2) sinon en pilotant directement la barre de lecture de l'appli (Apple Musique ne l'autorise pas via Windows)
        async Task SeekTo(double seconds)
        {
            try
            {
                var s = _mgr?.GetCurrentSession();
                if (s == null) return;
                bool ok = false;
                if (s.GetPlaybackInfo()?.Controls?.IsPlaybackPositionEnabled == true)
                {
                    var start = s.GetTimelineProperties().StartTime;
                    ok = await s.TryChangePlaybackPositionAsync((start + TimeSpan.FromSeconds(seconds)).Ticks);
                }
                if (!ok && Regex.IsMatch(s.SourceAppUserModelId ?? "", "apple|itunes", RegexOptions.IgnoreCase))
                    ok = await Task.Run(() => AppleMusicSeek(seconds));
                if (!ok) _seekHoldUntil = DateTime.MinValue;   // échec : on revient à la vraie position
            }
            catch (Exception ex) { Log(ex); _seekHoldUntil = DateTime.MinValue; }
        }

        static System.Windows.Automation.AutomationElement _amScrubber;

        static bool AppleMusicSeek(double seconds)
        {
            try
            {
                if (_amScrubber == null || !IsAlive(_amScrubber))
                {
                    _amScrubber = null;
                    foreach (var p in Process.GetProcessesByName("AppleMusic"))
                    {
                        var win = AutomationElement.RootElement.FindFirst(TreeScope.Children,
                            new PropertyCondition(AutomationElement.ProcessIdProperty, p.Id));
                        _amScrubber = win?.FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.AutomationIdProperty, "LCDScrubber"));
                        if (_amScrubber != null) break;
                    }
                }
                if (_amScrubber == null) return false;
                var rv = (RangeValuePattern)_amScrubber.GetCurrentPattern(RangeValuePattern.Pattern);
                rv.SetValue(Math.Clamp(seconds, rv.Current.Minimum, rv.Current.Maximum));
                return true;
            }
            catch { _amScrubber = null; return false; }
        }

        static bool IsAlive(System.Windows.Automation.AutomationElement el)
        {
            try { _ = el.Current.ProcessId; return true; } catch { return false; }
        }

        double SeekPreview(double x)
        {
            double w = Math.Max(1, Track.ActualWidth);
            _pos = _dur * Math.Clamp(x / w, 0, 1);
            _sinceFetch.Restart();
            TickProgress();
            return _pos;
        }

        async void OnKey(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Space: e.Handled = true; await Cmd("toggle"); break;
                case Key.Right: e.Handled = true; await Cmd("next"); break;
                case Key.Left: e.Handled = true; await Cmd("prev"); break;
                case Key.F11: case Key.F: e.Handled = true; ToggleFullscreen(); break;
                case Key.Escape when RemotePanelOpen: e.Handled = true; CloseRemotePanel(); break;
                case Key.Escape: if (_fullscreen) { e.Handled = true; ToggleFullscreen(); } break;
            }
        }

        void Cover_Click(object sender, MouseButtonEventArgs e) => _ = ReloadArt();
        void Fs_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

        void ToggleFullscreen()
        {
            _fullscreen = !_fullscreen;
            FsBtn.Content = _fullscreen ? "" : "";
            FsBtn.ToolTip = _fullscreen ? "Quitter le plein écran (Échap)" : "Plein écran (F11)";
            var hwnd = new WindowInteropHelper(this).Handle;
            if (_fullscreen)
            {
                // Fenêtre sans cadre posée exactement sur tout l'écran (barre des tâches comprise)
                _wasMaximized = WindowState == WindowState.Maximized;
                if (_wasMaximized) WindowState = WindowState.Normal;
                _restore = new Rect(Left, Top, Width, Height);
                var scr = WinForms.Screen.FromHandle(hwnd).Bounds;
                var m = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                var tl = m.Transform(new Point(scr.Left, scr.Top));
                var br = m.Transform(new Point(scr.Right, scr.Bottom));
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                SetCorners(hwnd, 1);                     // pas de coins arrondis en plein écran
                Left = tl.X; Top = tl.Y; Width = br.X - tl.X; Height = br.Y - tl.Y;
                Topmost = true;
            }
            else
            {
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                Left = _restore.Left; Top = _restore.Top; Width = _restore.Width; Height = _restore.Height;
                Topmost = _miTop.IsChecked;
                ApplyWindowStyle();
                if (_wasMaximized) WindowState = WindowState.Maximized;
            }
            PlayEntrance(subtle: true);
        }

        Rect _restore;
        bool _wasMaximized;

        static void SetCorners(IntPtr hwnd, int pref)
        {
            try { DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int)); } catch { }
        }

        void OnStateChanged()
        {
            // Une fenêtre agrandie déborde un peu de l'écran : on compense pour ne rien couper
            Root.Margin = WindowState == WindowState.Maximized && !_fullscreen ? new Thickness(7) : new Thickness(0);
            if (WindowState == WindowState.Normal) PlayEntrance(subtle: true);
        }

        // ================== Mise en page (colonne / côte à côte) ==================

        void Relayout()
        {
            double w = Stage.ActualWidth, h = Stage.ActualHeight;
            if (w <= 0 || h <= 0) return;
            bool wide = w / h > 1.15;

            Stage.ColumnDefinitions[0].Width = wide ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            Stage.ColumnDefinitions[1].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            Stage.RowDefinitions[1].Height = wide ? new GridLength(0) : GridLength.Auto;

            Grid.SetRowSpan(CoverHost, wide ? 2 : 1);
            Grid.SetRow(Info, wide ? 0 : 1);
            Grid.SetColumn(Info, wide ? 1 : 0);
            Grid.SetRowSpan(Info, wide ? 2 : 1);

            var align = wide ? TextAlignment.Left : TextAlignment.Center;
            var halign = wide ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            TitleText.TextAlignment = align; ArtistText.TextAlignment = align;
            AlbumPill.HorizontalAlignment = halign; Controls.HorizontalAlignment = halign;
            Info.Margin = wide ? new Thickness(Math.Min(80, w * .06), 0, 0, 0) : new Thickness(0, 26, 0, 0);
            Info.MaxWidth = wide ? 720 : 560;

            double titleSize = wide ? Math.Clamp(w * .045, 30, 60) : Math.Clamp(w * .075, 24, 34);
            TitleText.FontSize = titleSize;
            TitleText.LineHeight = Math.Round(titleSize * 1.18);
            TitleText.MaxHeight = TitleText.LineHeight * (wide ? 3 : 2) + 2;
            ArtistText.FontSize = wide ? Math.Clamp(w * .02, 17, 24) : 18;

            double size = wide
                ? Math.Min(h * .92, w * .45)
                : Math.Min(w * .92, h - Info.ActualHeight - 26);
            size = Math.Max(120, Math.Round(size));
            Cover.Width = Cover.Height = size;
            double r = Math.Round(Math.Clamp(size * .065, 14, 32));
            var cr = new CornerRadius(r);
            Cover.CornerRadius = cr; CoverArt.CornerRadius = cr; CoverPrev.CornerRadius = cr;
            if (Cover.Child is Grid g && g.Children[^1] is Border gloss) gloss.CornerRadius = cr;
        }

        // ================== Fenêtre / zone de notification ==================

        // Petite animation d'apparition du contenu (en plus de l'animation native de Windows)
        void PlayEntrance(bool subtle = false)
        {
            var d = TimeSpan.FromMilliseconds(subtle ? 260 : 380);
            Body.BeginAnimation(OpacityProperty, new DoubleAnimation(subtle ? .6 : 0, 1, d) { EasingFunction = EaseOut });
            var s = new DoubleAnimation(subtle ? .985 : .96, 1, d) { EasingFunction = EaseOut };
            ContentScale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
            ContentScale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
        }

        public void ShowWindow(bool activate)
        {
            _hiding = false;
            ShowActivated = activate;
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (activate) Activate();
            ShowActivated = true;
        }

        void HideToTray()
        {
            if (_hiding) return;
            if (_fullscreen) ToggleFullscreen();
            SavePlacement();
            _hiding = true;
            _armed = true;   // cachée : on se rouvrira quand la musique redémarre
            var d = TimeSpan.FromMilliseconds(160);
            var fade = new DoubleAnimation(0, d) { EasingFunction = EaseIn };
            fade.Completed += (_, __) => { if (_hiding) Hide(); _hiding = false; };
            var s = new DoubleAnimation(.97, d) { EasingFunction = EaseIn };
            ContentScale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
            ContentScale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
            Body.BeginAnimation(OpacityProperty, fade);
        }

        void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        void Close_Click(object sender, RoutedEventArgs e) => HideToTray();
        void Pin_Click(object sender, RoutedEventArgs e) => SetTopmost(!Topmost);

        void SetTopmost(bool on)
        {
            Topmost = on;
            _miTop.IsChecked = on;
            PinBtn.Content = on ? "" : "";
            if (on) PinBtn.Foreground = new SolidColorBrush(AccentColor); else PinBtn.ClearValue(ForegroundProperty);
        }

        void SetupTray()
        {
            _menu = new ContextMenu { Style = (Style)FindResource("TrayMenu"), Placement = PlacementMode.MousePoint };
            MenuItem Item(string text, Action act)
            {
                var mi = new MenuItem { Header = text };
                mi.Click += (_, __) => act();
                _menu.Items.Add(mi);
                return mi;
            }
            Item("Afficher", () => ShowWindow(true));
            _miTop = Item("Toujours au premier plan", () => SetTopmost(!Topmost));
            _miRemote = Item("Contrôler depuis le téléphone…", OpenRemotePanel);
            _miStartup = Item("Lancer au démarrage de Windows", ToggleStartup);
            _miStartup.IsChecked = IsStartupEnabled();
            _menu.Items.Add(new Separator());
            Item("Quitter", Quit);

            // Le menu doit prendre le focus pour se fermer quand on clique ailleurs
            _menu.Opened += (_, __) =>
            {
                if (PresentationSource.FromVisual(_menu) is HwndSource src) SetForegroundWindow(src.Handle);
            };

            System.Drawing.Icon icon = null;
            try { icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
            _tray = new WinForms.NotifyIcon
            {
                Icon = icon ?? System.Drawing.SystemIcons.Application,
                Text = "En ce moment",
                Visible = true
            };
            _tray.MouseUp += (_, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Left)
                {
                    if (IsVisible && WindowState != WindowState.Minimized && IsActive) HideToTray();
                    else ShowWindow(true);
                }
                else if (e.Button == WinForms.MouseButtons.Right)
                {
                    _menu.IsOpen = false;
                    _menu.IsOpen = true;
                }
            };
        }

        static bool IsStartupEnabled()
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunName) is string;
        }

        void ToggleStartup()
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k == null) return;
            if (IsStartupEnabled()) k.DeleteValue(RunName, false);
            else k.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
            _miStartup.IsChecked = IsStartupEnabled();
        }

        // ----- Taille et position : toujours entièrement visibles, et mémorisées -----

        static readonly string PlacementFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NowPlaying", "fenetre.txt");
        bool _placementDirty;

        void RestorePlacement()
        {
            var wa = SystemParameters.WorkArea;
            double w = Width, h = Height, l = double.NaN, t = double.NaN;
            try
            {
                var v = File.ReadAllText(PlacementFile).Split(';');
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                l = double.Parse(v[0], ci); t = double.Parse(v[1], ci); w = double.Parse(v[2], ci); h = double.Parse(v[3], ci);
            }
            catch { }

            w = Math.Clamp(w, MinWidth, wa.Width - 24);
            h = Math.Clamp(h, Math.Min(MinHeight, wa.Height - 24), wa.Height - 24);
            if (double.IsNaN(l) || double.IsNaN(t)) { l = wa.Left + (wa.Width - w) / 2; t = wa.Top + (wa.Height - h) / 2; }
            // si l'écran a changé, on ramène la fenêtre dans la zone visible
            l = Math.Clamp(l, wa.Left, wa.Right - w);
            t = Math.Clamp(t, wa.Top, wa.Bottom - h);

            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = w; Height = h; Left = l; Top = t;
        }

        void SavePlacement()
        {
            if (!_placementDirty || _fullscreen || WindowState != WindowState.Normal) return;
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PlacementFile));
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                File.WriteAllText(PlacementFile, string.Join(";", Left.ToString(ci), Top.ToString(ci), Width.ToString(ci), Height.ToString(ci)));
                _placementDirty = false;
            }
            catch { }
        }

        void Quit()
        {
            SavePlacement();
            _quitting = true;
            _remote?.Stop();
            _tray.Visible = false;
            _tray.Dispose();
            Application.Current.Shutdown();
        }

        static void Log(Exception ex) { try { File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nowplaying.log"), DateTime.Now + " " + ex + Environment.NewLine); } catch { } }

        public void SaveSnapshot(string path)
        {
            var rtb = new RenderTargetBitmap((int)Root.ActualWidth, (int)Root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(Root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        // ================== Windows 11 : coins arrondis, thème sombre, bordure ==================

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hwnd);

        void ApplyWindowStyle()
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                int dark = 1;      DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));    // DWMWA_USE_IMMERSIVE_DARK_MODE
                int round = 2;     DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));   // DWMWA_WINDOW_CORNER_PREFERENCE = arrondi
                int border = 0x00302A2A; DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int)); // DWMWA_BORDER_COLOR (0x00BBGGRR)
                int caption = 0x000B0707; DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
            }
            catch { }
        }
    }
}
