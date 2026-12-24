using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Park.Core.Localization;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI;

namespace Park.App.Views;

// 自製播放器覆蓋層：取代 WinUI 內建 MediaTransportControls。
// 版面依核准設計 v2：貼邊細進度線、時間藥丸、底部左右藥丸、右上圓鈕、
// 拖動時上方浮出即時預覽小視窗，播放中閒置自動隱藏。
internal sealed class CustomPlayerControls : Grid, IDisposable
{
    private static readonly Color White = Color.FromArgb(255, 255, 255, 255);

    private readonly MediaPlayer _player;
    private readonly bool _isLive;
    private readonly Action _togglePlay;
    private readonly Action? _next;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private readonly Grid _chrome = new();
    private readonly Border _timePill;
    private readonly TextBlock _timeText;
    private readonly Grid _seek;
    private readonly Border _track;
    private readonly Border _buffered;
    private readonly Border _played;
    private readonly Border _thumb;
    private readonly FontIcon _playIcon;
    private readonly FontIcon _volumeIcon;
    private readonly Slider _volumeSlider;
    private readonly TextBlock _rateText;
    private readonly Button _rateButton;
    private readonly Button _theaterButton;
    private readonly Button _pipButton;
    private readonly Button _fullscreenButton;
    private readonly Button _nextButton;
    private readonly Border? _nextPill;
    private readonly TextBlock? _nextLabel;

    private readonly StackPanel _preview;
    private readonly Border _previewFrame;
    private readonly TextBlock _previewTime;
    private MediaPlayerElement? _previewElement;
    private MediaPlayer? _previewPlayer;
    private Uri? _previewSource;
    private bool _previewLoaded;
    private long _lastPreviewSeek;
    private TimeSpan _previewTarget;

    private bool _chromeVisible = true;
    private bool _dragging;
    private bool _hoveringSeek;
    private bool _menuOpen;
    private bool _syncingVolume;
    private bool _disposed;
    private double _dragRatio;
    private long _lastActivity = Environment.TickCount64;

    internal CustomPlayerControls(
        MediaPlayer player,
        bool isLive,
        Action togglePlay,
        Action? next,
        string? cover,
        bool coverBlurred,
        Action theater,
        Action pip,
        Action fullscreen)
    {
        _player = player;
        _isLive = isLive;
        _togglePlay = togglePlay;
        _next = next;

        // 右上三顆圓鈕：劇場、畫中畫、全螢幕。
        _theaterButton = CircleButton("\uE7F4", theater);
        _pipButton = CircleButton("\uE8A7", pip);
        _fullscreenButton = CircleButton("\uE740", fullscreen);
        var topRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 12, 0),
        };
        topRight.Children.Add(_theaterButton);
        topRight.Children.Add(_pipButton);
        topRight.Children.Add(_fullscreenButton);
        _chrome.Children.Add(topRight);

        // 時間小藥丸（進度條左上方）。
        _timeText = new TextBlock { Foreground = new SolidColorBrush(White), FontSize = 12.5 };
        _timePill = new Border
        {
            Background = PillBrush(),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(14, 0, 0, 88),
            Child = _timeText,
        };
        _chrome.Children.Add(_timePill);

        // 貼齊左右邊緣的細進度線。
        _track = new Border
        {
            Height = 2.5,
            Background = new SolidColorBrush(Color.FromArgb(97, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _buffered = new Border
        {
            Height = 2.5,
            Background = new SolidColorBrush(Color.FromArgb(128, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 0,
        };
        _played = new Border
        {
            Height = 2.5,
            Background = new SolidColorBrush(White),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 0,
        };
        _thumb = new Border
        {
            Width = 11,
            Height = 11,
            CornerRadius = new CornerRadius(999),
            Background = new SolidColorBrush(White),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed,
        };
        _seek = new Grid
        {
            Height = 18,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 64),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            Visibility = isLive ? Visibility.Collapsed : Visibility.Visible,
        };
        _seek.Children.Add(_track);
        _seek.Children.Add(_buffered);
        _seek.Children.Add(_played);
        _seek.Children.Add(_thumb);
        _seek.PointerPressed += OnSeekPressed;
        _seek.PointerMoved += OnSeekMoved;
        _seek.PointerReleased += OnSeekReleased;
        _seek.PointerCaptureLost += OnSeekCaptureLost;
        _seek.PointerEntered += (_, _) => { _hoveringSeek = true; NotifyActivity(); Refresh(); };
        _seek.PointerExited += (_, _) =>
        {
            _hoveringSeek = false;
            if (!_dragging) HidePreview();
            Refresh();
        };
        _chrome.Children.Add(_seek);

        // 拖動預覽小視窗（進度條上方）。
        _previewFrame = new Border
        {
            Width = 144,
            Height = 81,
            CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
            BorderThickness = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(255, 16, 24, 38)),
        };
        _previewTime = new TextBlock
        {
            Foreground = new SolidColorBrush(White),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };
        _preview = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 92),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        _preview.Children.Add(_previewFrame);
        _preview.Children.Add(_previewTime);
        _chrome.Children.Add(_preview);

        // 左下藥丸：播放/暫停、下一集、音量、倍速。
        _playIcon = Icon("\uE769");
        var playButton = PillButton(_playIcon, () => { _togglePlay(); NotifyActivity(); Refresh(); });
        _nextButton = PillButton(Icon("\uE893"), () => _next?.Invoke());
        _nextButton.Visibility = next is null || isLive ? Visibility.Collapsed : Visibility.Visible;

        _volumeIcon = Icon("\uE767");
        var volumeButton = PillButton(_volumeIcon, () =>
        {
            _player.IsMuted = !_player.IsMuted;
            NotifyActivity();
            Refresh();
        });
        _volumeSlider = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            StepFrequency = 0.01,
            Width = 72,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _volumeSlider.ValueChanged += (_, e) =>
        {
            if (_syncingVolume) return;
            _player.IsMuted = e.NewValue <= 0;
            _player.Volume = e.NewValue;
            NotifyActivity();
            Refresh();
        };
        var volumeGroup = new StackPanel { Orientation = Orientation.Horizontal };
        volumeGroup.Children.Add(volumeButton);
        volumeGroup.Children.Add(_volumeSlider);
        volumeGroup.PointerEntered += (_, _) => _volumeSlider.Visibility = Visibility.Visible;
        volumeGroup.PointerExited += (_, _) => _volumeSlider.Visibility = Visibility.Collapsed;

        _rateText = new TextBlock
        {
            Foreground = new SolidColorBrush(White),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _rateButton = new Button
        {
            Content = _rateText,
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(9, 6, 9, 6),
            CornerRadius = new CornerRadius(999),
            Visibility = isLive ? Visibility.Collapsed : Visibility.Visible,
        };
        var rateMenu = new MenuFlyout();
        foreach (var rate in new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 })
        {
            var item = new MenuFlyoutItem { Text = FormatRate(rate) };
            var captured = rate;
            item.Click += (_, _) =>
            {
                _player.PlaybackSession.PlaybackRate = captured;
                NotifyActivity();
                Refresh();
            };
            rateMenu.Items.Add(item);
        }
        rateMenu.Opened += (_, _) => { _menuOpen = true; NotifyActivity(); };
        rateMenu.Closed += (_, _) => { _menuOpen = false; NotifyActivity(); };
        _rateButton.Flyout = rateMenu;

        var leftPill = Pill();
        leftPill.Children.Add(playButton);
        leftPill.Children.Add(_nextButton);
        leftPill.Children.Add(volumeGroup);
        leftPill.Children.Add(_rateButton);
        leftPill.HorizontalAlignment = HorizontalAlignment.Left;

        // 右下藥丸：「下一集」＋縮圖，沒有下一集就隱藏。
        Border? nextPill = null;
        if (next is not null && !isLive)
        {
            _nextLabel = new TextBlock
            {
                Foreground = new SolidColorBrush(White),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 6, 0),
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(_nextLabel);
            if (!coverBlurred && Uri.TryCreate(cover, UriKind.Absolute, out var coverUri) &&
                (coverUri.Scheme == Uri.UriSchemeHttp || coverUri.Scheme == Uri.UriSchemeHttps))
            {
                var image = new Image
                {
                    Width = 52,
                    Height = 29,
                    Stretch = Stretch.UniformToFill,
                };
                var bitmap = new BitmapImage { DecodePixelWidth = 156 };
                bitmap.UriSource = coverUri;
                image.Source = bitmap;
                image.ImageFailed += (_, _) => image.Visibility = Visibility.Collapsed;
                var thumbFrame = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Child = image,
                };
                content.Children.Add(thumbFrame);
            }
            var nextPillButton = new Button
            {
                Content = content,
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(999),
            };
            nextPillButton.Click += (_, _) => _next?.Invoke();
            nextPill = new Border
            {
                Background = PillBrush(),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 12, 12),
                Child = nextPillButton,
            };
            _nextPill = nextPill;
        }

        var leftPillFrame = new Border
        {
            Background = PillBrush(),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(5, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 0, 0, 12),
            Child = leftPill,
        };
        _chrome.Children.Add(leftPillFrame);
        if (nextPill is not null) _chrome.Children.Add(nextPill);

        Children.Add(_chrome);
        PointerMoved += (_, _) => NotifyActivity();
        SizeChanged += (_, _) => Refresh();
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        RefreshLabels();
        Refresh();
    }

    internal void SetPreviewSource(Uri? source)
    {
        if (_previewSource == source) return;
        _previewSource = source;
        _previewLoaded = false;
        if (_previewPlayer is not null)
        {
            _previewPlayer.Pause();
            _previewPlayer.Source = null;
        }
    }

    internal void SetTheaterVisible(bool visible) =>
        _theaterButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    internal void SetPipVisible(bool visible) =>
        _pipButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    internal void RefreshLabels()
    {
        ToolTipService.SetToolTip(_theaterButton, L.Tr("剧场宽屏"));
        ToolTipService.SetToolTip(_pipButton, L.Tr("置顶画中画"));
        ToolTipService.SetToolTip(_fullscreenButton, L.Tr("全屏"));
        ToolTipService.SetToolTip(_nextButton, L.Tr("下一集"));
        ToolTipService.SetToolTip(_rateButton, L.Tr("倍速"));
        if (_nextLabel is not null) _nextLabel.Text = L.Tr("下一集");
    }

    internal void NotifyActivity()
    {
        _lastActivity = Environment.TickCount64;
        if (!_chromeVisible)
        {
            _chromeVisible = true;
            _chrome.Opacity = 1;
            _chrome.IsHitTestVisible = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        if (_previewPlayer is not null)
        {
            _previewPlayer.Pause();
            _previewElement?.SetMediaPlayer(null);
            _previewPlayer.Source = null;
            _previewPlayer.Dispose();
            _previewPlayer = null;
            _previewElement = null;
        }
    }

    private void OnTick()
    {
        if (_disposed) return;
        Refresh();
        var playing = _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        if (_chromeVisible && playing && !_dragging && !_hoveringSeek && !_menuOpen &&
            Environment.TickCount64 - _lastActivity > 2500)
        {
            _chromeVisible = false;
            _chrome.Opacity = 0;
            _chrome.IsHitTestVisible = false;
            HidePreview();
        }
    }

    private void Refresh()
    {
        if (_disposed) return;
        var session = _player.PlaybackSession;
        var duration = session.NaturalDuration;
        var position = session.Position;
        var playing = session.PlaybackState == MediaPlaybackState.Playing;
        _playIcon.Glyph = playing ? "\uE769" : "\uE768";
        _volumeIcon.Glyph = _player.IsMuted || _player.Volume <= 0 ? "\uE74F" : "\uE767";
        _rateText.Text = FormatRate(session.PlaybackRate);
        if (_volumeSlider.Visibility == Visibility.Visible)
        {
            _syncingVolume = true;
            _volumeSlider.Value = _player.IsMuted ? 0 : _player.Volume;
            _syncingVolume = false;
        }
        _timeText.Text = _isLive
            ? "LIVE"
            : $"{FormatTime(_dragging ? TimeSpan.FromSeconds(_dragRatio * duration.TotalSeconds) : position)} / {FormatTime(duration)}";

        var width = _seek.ActualWidth;
        if (width <= 0 || _isLive) return;
        var ratio = _dragging
            ? _dragRatio
            : duration > TimeSpan.Zero ? Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0, 1) : 0;
        var buffered = duration > TimeSpan.Zero
            ? Math.Clamp(Math.Max(ratio, session.BufferingProgress), 0, 1)
            : 0;
        var height = _dragging || _hoveringSeek ? 4.5 : 2.5;
        _track.Height = height;
        _buffered.Height = height;
        _played.Height = height;
        _buffered.Width = width * buffered;
        _played.Width = width * ratio;
        _thumb.Visibility = _dragging || _hoveringSeek ? Visibility.Visible : Visibility.Collapsed;
        _thumb.Margin = new Thickness(Math.Clamp(width * ratio - 5.5, 0, Math.Max(0, width - 11)), 0, 0, 0);
    }

    private double RatioAt(PointerRoutedEventArgs e)
    {
        var width = _seek.ActualWidth;
        if (width <= 0) return 0;
        return Math.Clamp(e.GetCurrentPoint(_seek).Position.X / width, 0, 1);
    }

    private void OnSeekPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_isLive || !_player.PlaybackSession.CanSeek) return;
        _dragging = true;
        _dragRatio = RatioAt(e);
        _seek.CapturePointer(e.Pointer);
        NotifyActivity();
        ShowPreview(_dragRatio);
        Refresh();
        e.Handled = true;
    }

    private void OnSeekMoved(object sender, PointerRoutedEventArgs e)
    {
        NotifyActivity();
        if (_isLive || !_player.PlaybackSession.CanSeek) return;
        var ratio = RatioAt(e);
        if (_dragging) _dragRatio = ratio;
        ShowPreview(ratio);
        Refresh();
        if (_dragging) e.Handled = true;
    }

    private void OnSeekReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        var session = _player.PlaybackSession;
        if (!_isLive && session.CanSeek && session.NaturalDuration > TimeSpan.Zero)
            session.Position = TimeSpan.FromSeconds(_dragRatio * session.NaturalDuration.TotalSeconds);
        HidePreview();
        NotifyActivity();
        Refresh();
        e.Handled = true;
    }

    private void OnSeekCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        HidePreview();
        Refresh();
    }

    private void ShowPreview(double ratio)
    {
        var duration = _player.PlaybackSession.NaturalDuration;
        if (_isLive || duration <= TimeSpan.Zero) return;
        var target = TimeSpan.FromSeconds(ratio * duration.TotalSeconds);
        _previewTime.Text = FormatTime(target);
        _previewTarget = target;
        var width = ActualWidth;
        if (width > 0)
        {
            var left = Math.Clamp(width * ratio - 72, 4, Math.Max(4, width - 148));
            _preview.Margin = new Thickness(left, 0, 0, 92);
        }
        _preview.Visibility = Visibility.Visible;

        if (_previewSource is null) return;
        try
        {
            EnsurePreviewPlayer();
            if (_previewPlayer is null) return;
            var now = Environment.TickCount64;
            if (_previewLoaded && now - _lastPreviewSeek < 120) return;
            _lastPreviewSeek = now;
            if (!_previewLoaded) return;
            if (_previewPlayer.PlaybackSession.CanSeek)
                _previewPlayer.PlaybackSession.Position = target;
            // 靜音播放讓預覽畫面即時更新，隱藏時暫停。
            _previewPlayer.Play();
        }
        catch
        {
            // 預覽失敗只保留時間標籤，不影響主播放。
        }
    }

    private void EnsurePreviewPlayer()
    {
        if (_previewPlayer is not null && _previewLoaded) return;
        if (_previewPlayer is null)
        {
            _previewPlayer = new MediaPlayer
            {
                AutoPlay = false,
                IsMuted = true,
                Volume = 0,
            };
            _previewPlayer.CommandManager.IsEnabled = false;
            _previewPlayer.MediaOpened += (_, _) =>
            {
                _previewLoaded = true;
                if (_preview.Visibility != Visibility.Visible || _previewPlayer is null) return;
                if (_previewPlayer.PlaybackSession.CanSeek)
                    _previewPlayer.PlaybackSession.Position = _previewTarget;
                _previewPlayer.Play();
            };
            _previewPlayer.MediaFailed += (_, _) => _previewLoaded = false;
            _previewElement = new MediaPlayerElement
            {
                AreTransportControlsEnabled = false,
                AutoPlay = false,
            };
            _previewElement.SetMediaPlayer(_previewPlayer);
            _previewFrame.Child = _previewElement;
        }
        if (!_previewLoaded && _previewSource is not null && _previewPlayer.Source is null)
            _previewPlayer.Source = MediaSource.CreateFromUri(_previewSource);
    }

    private void HidePreview()
    {
        _preview.Visibility = Visibility.Collapsed;
        try { _previewPlayer?.Pause(); } catch { }
    }

    private static FontIcon Icon(string glyph) => new()
    {
        Glyph = glyph,
        FontSize = 17,
        Foreground = new SolidColorBrush(White),
    };

    private static Button PillButton(FontIcon icon, Action onClick)
    {
        var button = new Button
        {
            Content = icon,
            Width = 34,
            Height = 34,
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(999),
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Button CircleButton(string glyph, Action onClick)
    {
        var button = new Button
        {
            Content = Icon(glyph),
            Width = 38,
            Height = 38,
            Background = PillBrush(),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(999),
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static StackPanel Pill() => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 2,
    };

    private static Brush PillBrush()
    {
        try
        {
            var tint = Color.FromArgb(255, 20, 20, 20);
            return new AcrylicBrush
            {
                TintColor = tint,
                TintOpacity = 0.55,
                TintLuminosityOpacity = 0.55,
                FallbackColor = Color.FromArgb(140, 20, 20, 20),
            };
        }
        catch
        {
            return new SolidColorBrush(Color.FromArgb(140, 20, 20, 20));
        }
    }

    private static string FormatRate(double rate) =>
        rate.ToString("0.##", CultureInfo.InvariantCulture) + "×";

    private static string FormatTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
    }
}
