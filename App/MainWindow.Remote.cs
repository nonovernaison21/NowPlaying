using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using QRCoder;
using Windows.Media;

namespace NowPlaying
{
    // ================== Télécommande depuis le téléphone (même Wi-Fi) ==================
    public partial class MainWindow
    {
        static readonly string RemoteFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NowPlaying", "telecommande.txt");

        RemoteServer _remote;
        string _remoteToken;
        bool _remoteEnabled;

        // ce que le téléphone affiche (mis à jour en même temps que la fenêtre)
        string _rTitle = "", _rArtist = "", _rAlbum = "", _rApp = "";
        bool? _rShuffle;
        int? _rRepeat;
        BitmapSource _artImg;
        int _artVer, _artJpegVer = -1;
        byte[] _artJpeg;

        void SetupRemote()
        {
            try
            {
                var lines = File.ReadAllLines(RemoteFile);
                _remoteToken = lines[0].Trim();
                _remoteEnabled = lines.Length > 1 && lines[1].Trim() == "1";
            }
            catch { }
            if (string.IsNullOrEmpty(_remoteToken) || _remoteToken.Length < 12)
                _remoteToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(9)).ToLowerInvariant();

            _remote = new RemoteServer(_remoteToken, RemoteState, RemoteArt,
                (a, v) => Dispatcher.InvokeAsync(() => RemoteCmd(a, v)).Task.Unwrap());
            if (_remoteEnabled) StartRemote();
            _miRemote.IsChecked = _remote.IsRunning;
        }

        bool StartRemote()
        {
            try { _remote.Start(); return true; }
            catch (Exception ex) { Log(ex); return false; }
        }

        void SaveRemote()
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(RemoteFile));
                File.WriteAllLines(RemoteFile, new[] { _remoteToken, _remoteEnabled ? "1" : "0" });
            }
            catch { }
        }

        string RemoteUrl()
        {
            string ip = RemoteServer.LocalIp();
            return ip == null ? null : $"http://{ip}:{_remote.Port}/?k={_remoteToken}";
        }

        // ----- Réponses au téléphone (appelées depuis le serveur, hors de l'interface) -----

        string RemoteState()
        {
            var vol = SystemVolume.Get();
            return Dispatcher.Invoke(() =>
            {
                var a = AccentColor;
                return JsonSerializer.Serialize(new
                {
                    idle = _idle,
                    title = _rTitle, artist = _rArtist, album = _rAlbum, app = _rApp,
                    playing = _playing && !_idle,
                    pos = Math.Round(CurrentPos(), 2),
                    dur = Math.Round(_dur, 2),
                    art = _artVer, hasArt = _artImg != null,
                    accent = $"#{a.R:x2}{a.G:x2}{a.B:x2}",
                    vol = vol?.vol, muted = vol?.muted ?? false,
                    shuffle = _rShuffle, repeat = _rRepeat,
                });
            });
        }

        byte[] RemoteArt() => Dispatcher.Invoke(() =>
        {
            if (_artImg == null) return null;
            if (_artJpegVer == _artVer && _artJpeg != null) return _artJpeg;
            try
            {
                BitmapSource src = _artImg;
                double sc = Math.Min(1, 640.0 / Math.Max(src.PixelWidth, src.PixelHeight));
                if (sc < 1) src = new TransformedBitmap(src, new ScaleTransform(sc, sc));
                var enc = new JpegBitmapEncoder { QualityLevel = 88 };
                enc.Frames.Add(BitmapFrame.Create(src));
                using var ms = new MemoryStream();
                enc.Save(ms);
                _artJpeg = ms.ToArray(); _artJpegVer = _artVer;
                return _artJpeg;
            }
            catch (Exception ex) { Log(ex); return null; }
        });

        async Task RemoteCmd(string a, string v)
        {
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double x);
            switch (a)
            {
                case "toggle": case "next": case "prev":
                    await Cmd(a); break;
                case "seek":
                    if (_dur <= 0) return;
                    x = Math.Clamp(x, 0, _dur);
                    _pos = x; _sinceFetch.Restart();
                    _seekHoldUntil = DateTime.Now.AddSeconds(2.5);
                    await SeekTo(x);
                    break;
                case "vol":
                    await Task.Run(() => SystemVolume.Set(x)); break;
                case "mute":
                    await Task.Run(SystemVolume.ToggleMute); break;
                case "shuffle":
                case "repeat":
                    try
                    {
                        var s = _mgr?.GetCurrentSession();
                        var pb = s?.GetPlaybackInfo();
                        if (pb == null) return;
                        if (a == "shuffle") await s.TryChangeShuffleActiveAsync(!(pb.IsShuffleActive ?? false));
                        else
                        {
                            var next = (pb.AutoRepeatMode ?? MediaPlaybackAutoRepeatMode.None) switch
                            {
                                MediaPlaybackAutoRepeatMode.None => MediaPlaybackAutoRepeatMode.List,
                                MediaPlaybackAutoRepeatMode.List => MediaPlaybackAutoRepeatMode.Track,
                                _ => MediaPlaybackAutoRepeatMode.None,
                            };
                            await s.TryChangeAutoRepeatModeAsync(next);
                        }
                        await Task.Delay(250);
                        await Refresh();
                    }
                    catch (Exception ex) { Log(ex); }
                    break;
            }
        }

        // ----- Panneau avec le QR code -----

        bool RemotePanelOpen => RemotePanel.Visibility == Visibility.Visible;

        void Remote_Click(object sender, RoutedEventArgs e) => OpenRemotePanel();
        void RemoteClose_Click(object sender, RoutedEventArgs e) => CloseRemotePanel();
        void RemoteBackdrop_Down(object sender, MouseButtonEventArgs e) { if (e.OriginalSource == RemotePanel) CloseRemotePanel(); }

        public void OpenRemotePanel()
        {
            if (!IsVisible || WindowState == WindowState.Minimized) ShowWindow(true);
            UpdateRemotePanel();
            if (RemotePanelOpen) return;
            RemotePanel.Visibility = Visibility.Visible;
            var d = TimeSpan.FromMilliseconds(260);
            RemotePanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = EaseOut });
            var s = new DoubleAnimation(.92, 1, d) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .3 } };
            RemoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
            RemoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
        }

        void CloseRemotePanel()
        {
            if (!RemotePanelOpen) return;
            var d = TimeSpan.FromMilliseconds(160);
            var fade = new DoubleAnimation(0, d) { EasingFunction = EaseIn };
            fade.Completed += (_, __) => { if (RemotePanel.Opacity < .01) RemotePanel.Visibility = Visibility.Collapsed; };
            RemotePanel.BeginAnimation(OpacityProperty, fade);
            var s = new DoubleAnimation(.95, d) { EasingFunction = EaseIn };
            RemoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
            RemoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
        }

        void RemoteToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_remote.IsRunning) { _remote.Stop(); _remoteEnabled = false; }
            else _remoteEnabled = StartRemote();
            SaveRemote();
            UpdateRemotePanel();
            if (_miRemote != null) _miRemote.IsChecked = _remote.IsRunning;
        }

        void UpdateRemotePanel()
        {
            bool on = _remote.IsRunning;
            string url = on ? RemoteUrl() : null;
            RemoteToggle.Content = on ? "Désactiver" : "Activer";
            RemoteToggle.Tag = on ? "off" : "on";
            FirewallLink.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

            if (on && url != null)
            {
                QrImg.Source = MakeQr(url);
                QrBox.Visibility = Visibility.Visible;
                RemoteUrlText.Text = url.Substring(0, url.IndexOf("/?"));
                RemoteUrlText.Visibility = Visibility.Visible;
                RemoteHint.Text = "Scanne ce code avec l'appareil photo de ton téléphone. Il doit être connecté au même Wi-Fi que ce PC.";
            }
            else
            {
                QrBox.Visibility = Visibility.Collapsed;
                RemoteUrlText.Visibility = Visibility.Collapsed;
                RemoteHint.Text = on
                    ? "Ce PC n'est connecté à aucun réseau. Connecte-le au Wi-Fi, puis rouvre ce panneau."
                    : "Contrôle la musique depuis ton téléphone : lecture, titres, position dans le morceau et volume. Il suffit d'être sur le même Wi-Fi que ce PC.";
            }
        }

        static BitmapSource MakeQr(string text)
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8, false);
            return Decode(png);
        }

        // Autorise l'app dans le pare-feu Windows (si on a refusé la demande, ou si le Wi-Fi est en « réseau public »)
        void Firewall_Click(object sender, MouseButtonEventArgs e)
        {
            string exe = Environment.ProcessPath;
            string ports = $"{RemoteServer.BasePort}-{RemoteServer.BasePort + RemoteServer.PortCount - 1}";
            string args = $"/c netsh advfirewall firewall delete rule name=all program=\"{exe}\" & " +
                          $"netsh advfirewall firewall add rule name=\"NowPlaying telecommande\" dir=in action=allow " +
                          $"program=\"{exe}\" protocol=TCP localport={ports} profile=any";
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", args)
                {
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                });
                RemoteHint.Text = "C'est réglé : réessaie sur le téléphone. Il doit être connecté au même Wi-Fi que ce PC.";
            }
            catch { /* l'utilisateur a refusé la demande d'autorisation */ }
        }
    }
}
