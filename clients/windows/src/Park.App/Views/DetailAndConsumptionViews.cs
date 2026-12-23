using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Park.App.Controls;
using Park.App.Interop;
using Park.App.Services;
using Park.App.Shell;
using Park.App.Theme;
using Park.Core.Configuration;
using Park.Core.Localization;
using Park.Core.Models;
using Park.Library;
using NoteEntry = Park.Native.Bindings.NovelNote;
using Windows.Media.Core;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;
using Windows.System;

namespace Park.App.Views;

internal sealed class ReaderSurface : Grid
{
    internal Action? RefreshLabels { get; set; }
    internal Microsoft.Win32.SafeHandles.SafeFileHandle? DisplayRequest { get; set; }
}

public static class WorkDetailAndReadersViews
{
    private static bool AcceptsShortcut(MainWindow window, KeyRoutedEventArgs args)
    {
        if (args.Handled || window.IsGated || !window.IsActiveWindow) return false;
        foreach (var modifier in new[] { VirtualKey.Menu, VirtualKey.Control, VirtualKey.Shift, VirtualKey.LeftWindows, VirtualKey.RightWindows })
            if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(modifier)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return false;
        for (var node = args.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is TextBox or RichEditBox or PasswordBox or NumberBox or ComboBox or Slider
                or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or MenuFlyoutPresenter or ContentDialog) return false;
        return true;
    }

    public static FrameworkElement CreateWorkDetailView(
        WorkItem initialWork,
        MainWindow hostWindow,
        WorkNavigationCallbacks callbacks,
        WorkDetail? openedDetail = null)
    {
        var record = AppHost.Instance.Sources.GetSource(initialWork.Source);
        if (record is not null && (record.Manifest.Capabilities.MetadataOnly ||
            record.Manifest.Capabilities is { RankingOnly: true, MetadataDetail: true }))
            return WorkInformation.Create(initialWork, record.Manifest, hostWindow);
        var c = ParkTheme.Current;
        var stageHost = new Grid { Padding = new Thickness(24, 18, 24, 32) };

        var revealBlockedTemporarily = false;

        async Task LoadDetailAsync(SiteVerification? resume = null)
        {
            stageHost.Children.Clear();
            stageHost.Children.Add(ParkKit.PageLoading());
            // 验证后重读仍属于当前详情页，关闭标签时撤销未完成的请求。
            using var request = new CancellationTokenSource();
            void Leave(object sender, RoutedEventArgs e) => request.Cancel();
            if (resume != null) stageHost.Unloaded += Leave;
            try
            {
                var srcRec = AppHost.Instance.Sources.GetSource(initialWork.Source);
                var detail = openedDetail ?? await AppHost.Instance.Sources.FetchDetailAsync(initialWork.Source, initialWork.Id, initialWork, request.Token,
                    review: (page, token) => SiteReview.ShowAsync(stageHost, hostWindow, page, token),
                    resume: resume, manualVerification: true);
                request.Token.ThrowIfCancellationRequested();
                var isFav = await AppHost.Instance.Library.IsFavoriteAsync(detail.Item.Source, detail.Item.Id);
                var chProgress = await AppHost.Instance.Library.GetChapterProgressAsync(detail.Item.Source, detail.Item.Id);
                var recentHist = await AppHost.Instance.Library.GetWorkHistoryAsync(detail.Item);
                var tagLabels = await DetailTagMenu.ReadLabelsAsync(detail);

                stageHost.DispatcherQueue.TryEnqueue(() =>
                {
                    stageHost.Children.Clear();
                    if (!revealBlockedTemporarily && AppHost.Instance.CurrentBlockEngine.IsBlocked(detail))
                    {
                        var revealBtn = ParkKit.TonalButton(L.Tr("临时显示本页已屏蔽内容"), "\uE7B3", onClick: () =>
                        {
                            revealBlockedTemporarily = true;
                            _ = LoadDetailAsync();
                        });
                        stageHost.Children.Add(ParkKit.EmptyState("\uE7BA", L.Tr("已隐藏屏蔽内容"), detail.Item.Source, revealBtn));
                        return;
                    }

                    var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                    var outer = new StackPanel { Spacing = 24, MaxWidth = 1220 };

                    var aspect = CoverLayoutHelper.ItemAspect(detail.Item, srcRec?.Manifest.Category);
                    double coverWidth = aspect > 1.15 ? 320 : 220;
                    const double columnSpacing = 20;
                    var heroGrid = new Grid { ColumnSpacing = columnSpacing };
                    heroGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    heroGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(coverWidth) });
                    heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var coverBox = new Grid
                    {
                        Width = coverWidth,
                        VerticalAlignment = VerticalAlignment.Top,
                        MaxHeight = 420,
                        CornerRadius = new CornerRadius(12),
                        Background = c.Card,
                        BorderBrush = c.OutlineVariant,
                        BorderThickness = new Thickness(1),
                    };
                    var phIcon = new FontIcon
                    {
                        Glyph = ParkKit.MediaSemanticGlyph(detail.Item.MediaKind),
                        FontSize = 40,
                        Foreground = c.OnSurfaceVariant,
                    };
                    var coverImg = new Image { Stretch = Stretch.Uniform };
                    coverBox.Children.Add(phIcon);
                    coverBox.Children.Add(coverImg);
                    if (!string.IsNullOrEmpty(detail.Item.Cover))
                        WorkCardBuilder.BindCover(srcRec?.Manifest,detail.Item.Cover,coverImg,phIcon,detail.Item.CoverBlurred);
                    heroGrid.Children.Add(coverBox);

                    var rightCol = new StackPanel { Spacing = 14 };
                    var title = new TextBlock
                    {
                        Text = detail.Item.Title, FontFamily = ParkTheme.SerifFont, FontSize = 28, FontWeight = FontWeights.SemiBold,
                        Foreground = c.OnSurface, TextWrapping = TextWrapping.Wrap,
                        MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    void FullText(TextBlock block)
                    {
                        ToolTipService.SetToolTip(block, new TextBlock
                        {
                            Text = block.Text, TextWrapping = TextWrapping.Wrap, MaxWidth = 480,
                        });
                        rightCol.Children.Add(block);
                    }
                    FullText(title);
                    bool hasSubtitle = !string.IsNullOrWhiteSpace(detail.Item.Subtitle) && detail.Item.Subtitle != detail.Item.Title;
                    if (hasSubtitle)
                    {
                        FullText(new TextBlock
                        {
                            Text = detail.Item.Subtitle, FontFamily = ParkTheme.SansFont, FontSize = 14,
                            Foreground = c.OnSurfaceVariant, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
                        });
                    }

                    // Primary + Secondary Action Bar
                    var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                    if (srcRec?.Manifest is { Category: "onlineGame", Capabilities.OnlineGame: true })
                        actionRow.Children.Add(ParkKit.PrimaryButton(L.Tr("开始游戏"), onClick: () =>
                            hostWindow.NavigatePrimary(() => GamePlayerView.Create(detail.Item,srcRec.ScriptSha256,hostWindow))));
                    if (srcRec?.Manifest is { Category:"game",Capabilities.GameResources:true })
                        actionRow.Children.Add(ParkKit.TonalButton(L.Tr("查看游戏资源"), onClick:() =>
                            hostWindow.NavigatePrimary(() => new GameResourceView(detail.Item,hostWindow))));

                    var primaryLabel = detail.Item.MediaKind switch
                    {
                        "video" or "voice" => L.Tr("播放"),
                        "novel" => L.Tr("阅读"),
                        "article" => L.Tr("阅读"),
                        _ => L.Tr("阅读"),
                    };

                    FrameworkElement? voiceDirectory = null;
                    if (detail.Item.MediaKind == "voice" && detail.Item.RawJson["voiceRoot"] is System.Text.Json.Nodes.JsonObject root &&
                        root["type"]?.ToString() == "directory" && root["id"]?.ToString() is { Length: > 0 } rootId && srcRec != null)
                    {
                        voiceDirectory = VoiceDirectoryView.Create(detail, rootId, srcRec.ScriptSha256, ReviewSection, (album, track) =>
                        {
                            chProgress.TryGetValue(track.Id, out var progress);
                            OpenConsumptionView(album, track.Id, track.Title, 0, progress?.Position ?? 0, hostWindow);
                        });
                        actionRow.Children.Add(ParkKit.PrimaryButton(L.Tr("目录"), "\uE8FD", () => voiceDirectory.StartBringIntoView()));
                    }
                    else if (detail.EffectiveChapters.Count > 0)
                    {
                        var target = PlaybackResolver.Resolve(detail, recentHist, chProgress);
                        var label = recentHist?.ChapterId == target.ChapterId && detail.Item.MediaKind is "comic" or "novel"
                            ? L.Tr("继续阅读") : primaryLabel;
                        actionRow.Children.Add(ParkKit.PrimaryButton(label, "\uE768", () =>
                            OpenConsumptionView(detail, target.ChapterId, target.ChapterTitle, target.Page, target.PositionSeconds, hostWindow)));
                    }

                    var favBtn = ParkKit.TonalButton(L.Tr("收藏"), isFav ? "\uE735" : "\uE734", selected: isFav);
                    var favoriteStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                    int favoriteRevision = 0;
                    async Task ReadFavoriteAsync()
                    {
                        int revision = ++favoriteRevision;
                        try
                        {
                            bool current = await AppHost.Instance.Library.IsFavoriteAsync(detail.Item.Source, detail.Item.Id);
                            if (!favBtn.IsLoaded || favoriteRevision != revision) return;
                            ParkKit.SetTonalButtonSelection(favBtn, current, current ? "\uE735" : "\uE734");
                        }
                        catch (Exception) { if (favBtn.IsLoaded) FavoriteError(); }
                    }
                    void FavoriteError()
                    {
                        favoriteStatus.Text = L.Tr("操作失败，请重试");
                        favoriteStatus.Visibility = Visibility.Visible;
                    }
                    void WorkChanged(string uid)
                    {
                        if (uid == detail.Item.Uid) favBtn.DispatcherQueue.TryEnqueue(() => _ = ReadFavoriteAsync());
                    }
                    favBtn.Loaded += (_, _) => { AppHost.Instance.Library.WorkChanged += WorkChanged; _ = ReadFavoriteAsync(); };
                    favBtn.Unloaded += (_, _) => { favoriteRevision++; AppHost.Instance.Library.WorkChanged -= WorkChanged; };
                    favBtn.Click += async (_, _) =>
                    {
                        if (!favBtn.IsEnabled) return;
                        favBtn.IsEnabled = false;
                        favoriteStatus.Visibility = Visibility.Collapsed;
                        try { await FavoriteCommand.ToggleAsync(favBtn, detail.Item, callbacks); }
                        catch (Exception) { if (favBtn.IsLoaded) FavoriteError(); }
                        finally { favBtn.IsEnabled = true; }
                    };
                    actionRow.Children.Add(favBtn);
                    if (detail.Chapters is { Count: > 0 } && detail.CanSubscribeWork)
                    {
                        var subscribe=ParkKit.TonalButton(L.Tr("订阅作品更新"));
                        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(subscribe,L.Tr("订阅作品更新"));
                        CancellationTokenSource? saving=null;
                        subscribe.Unloaded+=(_,_)=>saving?.Cancel();
                        subscribe.Click+=async (_,_) => {
                            if(saving is not null)return;
                            using var request=new CancellationTokenSource();saving=request;subscribe.IsEnabled=false;
                            try {
                                var app=AppHost.Instance;
                                var normalize = (string source, string dimension, string input, CancellationToken token) =>
                                    app.Sources.NormalizeSubscriptionAsync(source, dimension, input, token,
                                        (page, reviewToken) => SiteReview.ShowAsync(stageHost, hostWindow, page, reviewToken));
                                var result=await DetailSubscriptions.SaveAsync(app.Database,detail.Item.Source,"work",detail.Item.Id,
                                    detail.Item.Title,normalize,request.Token);
                                if(!request.IsCancellationRequested){
                                    favoriteStatus.Text=result.Added?L.Tr("已添加更新订阅"):L.Tr("该订阅目标已存在");
                                    favoriteStatus.Visibility=Visibility.Visible;
                                }
                            }
                            catch(OperationCanceledException) when(request.IsCancellationRequested){ }
                            catch(Exception){if(subscribe.IsLoaded)FavoriteError();}
                            finally{saving=null;subscribe.IsEnabled=true;}
                        };
                        actionRow.Children.Add(subscribe);
                    }

                    bool descending = false;
                    var capabilities = srcRec?.Manifest.Capabilities;
                    if (Park.Library.DownloadCoordinator.IsAttachmentBundle(detail.Item))
                    {
                        var bundleButton = ParkKit.TonalButton(L.Tr("下载"));
                        bundleButton.Click += async (_, _) =>
                        {
                            bundleButton.IsEnabled = false;
                            try
                            {
                                await AppHost.Instance.Downloads.EnqueueNativeAsync(detail.Item, []);
                                ParkKit.SetTonalButtonLabel(bundleButton,L.Tr("已加入下载队列"));
                            }
                            catch { ParkKit.SetTonalButtonLabel(bundleButton,L.Tr("重试")); bundleButton.IsEnabled = true; }
                        };
                        actionRow.Children.Add(bundleButton);
                    }
                    else if ((capabilities?.Chapter == true || capabilities?.TextChapter == true ||
                        detail.Item.MediaKind == "video" && capabilities?.Videos == true && srcRec?.Manifest.Category != "live") && detail.EffectiveChapters.Count > 0)
                    {
                        actionRow.Children.Add(ParkKit.TonalButton(L.Tr("下载"), "\uE896", onClick: async () =>
                            await ChapterDirectory.ChooseAsync(hostWindow, detail, true)));
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                stageHost.Children.Clear();
                stageHost.Children.Add(ParkKit.EmptyState("\uE783", L.Tr("加载失败"), ex.Message));
            }
        }
        _ = LoadDetailAsync();
        return stageHost;
    }

    // ... rest of the file would continue, but for this call we are testing the mechanism
}