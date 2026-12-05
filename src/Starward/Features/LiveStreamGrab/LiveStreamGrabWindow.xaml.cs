using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Starward.Features.Account;
using Starward.Features.LiveStreamGrab.Bilibili;
using Starward.Features.LiveStreamGrab.Qr;
using Starward.Helpers;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;

namespace Starward.Features.LiveStreamGrab;

/// <summary>
/// 「直播间抢码」窗口：横向平台标签（哔哩哔哩 / 本地图片）+ 纵向任务列表。
/// <para>
/// 哔哩哔哩页签填写直播间后创建任务，任务在后台持续解码直播流最新画面并识别登录二维码；
/// 左侧表单在「查看已提交任务」时切成只读，点回平台标签页恢复未提交的草稿。
/// 本地图片页签拖入 / 选择一张含登录二维码的截图，识别后立即用当前通行证确认。
/// </para>
/// </summary>
[INotifyPropertyChanged]
public sealed partial class LiveStreamGrabWindow : WindowBase
{

    private readonly ILogger<LiveStreamGrabWindow> _logger = AppConfig.GetLogger<LiveStreamGrabWindow>();

    private readonly LiveStreamGrabService _service = AppConfig.GetService<LiveStreamGrabService>();

    private readonly QrClaimService _claimService = AppConfig.GetService<QrClaimService>();

    private readonly PassportAccountService _accountService = AppConfig.GetService<PassportAccountService>();

    private readonly QrCodeScanner _scanner = new();

    private readonly CancellationTokenSource _cancellation = new();

    /// <summary>哔哩哔哩页签里还没提交的输入，切换标签页时保存 / 恢复。</summary>
    private string _bilibiliDraft = "";

    /// <summary>正在查看哪个已提交任务；非空时表单只读。</summary>
    private LiveStreamGrabTask? _viewingTask;

    private bool _scanningImage;


    public LiveStreamGrabWindow()
    {
        this.InitializeComponent();
        // Pivot 的标签只在“切换”时触发 SelectionChanged，点已经激活的标签不会触发；
        // 查看已提交任务时点回当前标签需要能恢复编辑态，所以额外挂一个 handledEventsToo 的 Tapped。
        Pivot_Platform.AddHandler(UIElement.TappedEvent, new TappedEventHandler(Pivot_Platform_Tapped), true);
        InitializeWindow();
        _service.Attach(DispatcherQueue);
        Tasks.CollectionChanged += Tasks_CollectionChanged;
        WeakReferenceMessenger.Default.Register<PassportAccountChangedMessage>(this, (_, _) => UpdatePassportAccount());
        Closed += LiveStreamGrabWindow_Closed;
        UpdatePassportAccount();
        UpdateNoTaskHint();
    }



    /// <summary>纵向任务列表（服务和窗口共用同一个集合）。</summary>
    public ObservableCollection<LiveStreamGrabTask> Tasks => _service.Tasks;


    public string PassportDisplayName { get; set => SetProperty(ref field, value); } = "";

    public string PassportIdText { get; set => SetProperty(ref field, value); } = "";

    public Visibility NotLoggedInVisibility { get; set => SetProperty(ref field, value); } = Visibility.Collapsed;

    public Visibility ViewingTaskVisibility { get; set => SetProperty(ref field, value); } = Visibility.Collapsed;



    private void InitializeWindow()
    {
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        Title = Lang.ToolboxSetting_LiveStreamGrab;
        RootGrid.RequestedTheme = ShouldAppsUseDarkMode() ? ElementTheme.Dark : ElementTheme.Light;
        SystemBackdrop = new DesktopAcrylicBackdrop();
        AdaptTitleBarButtonColorToActuallTheme();
        SetDragRectangles(new RectInt32(0, 0, 100000, (int)(48 * UIScale)));
        SetIcon();
        CenterInScreen(1060, 700);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsResizable = true;
            presenter.PreferredMinimumWidth = (int)(900 * UIScale);
            presenter.PreferredMinimumHeight = (int)(560 * UIScale);
        }
    }



    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            TextBox_RoomInput.Text = _bilibiliDraft;
            TextBox_BilibiliCookie.Text = AppConfig.LiveStreamGrabBilibiliCookie ?? "";
            UpdatePassportAccount();
            UpdateNoTaskHint();
            UpdateFormState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Load the live stream grab window");
        }
    }



    private void RootGrid_Unloaded(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= RootGrid_Loaded;
        RootGrid.Unloaded -= RootGrid_Unloaded;
    }



    private void LiveStreamGrabWindow_Closed(object sender, WindowEventArgs args)
    {
        try
        {
            _cancellation.Cancel();
        }
        catch
        {
        }
        SetViewingTask(null);
        Tasks.CollectionChanged -= Tasks_CollectionChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _service.Detach();
        this.Closed -= LiveStreamGrabWindow_Closed;
        this.Bindings.StopTracking();
    }



    private void Tasks_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        UpdateNoTaskHint();
    }



    private void UpdateNoTaskHint()
    {
        try
        {
            TextBlock_NoTask.Visibility = Tasks.Count is 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch
        {
        }
    }



    private void UpdatePassportAccount()
    {
        try
        {
            if (_accountService.TokenSet is { } tokenSet && tokenSet.HasStoken)
            {
                PassportDisplayName = tokenSet.DisplayName ?? "";
                PassportIdText = tokenSet.Aid > 0 ? $"ID {tokenSet.Aid}" : "";
                NotLoggedInVisibility = Visibility.Collapsed;
                Button_StartGrab.IsEnabled = true;
            }
            else
            {
                PassportDisplayName = "";
                PassportIdText = "";
                NotLoggedInVisibility = Visibility.Visible;
                Button_StartGrab.IsEnabled = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Refresh the passport account");
        }
    }



    #region 平台标签页 / 表单状态




    private void Pivot_Platform_SelectionChanged(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        try
        {
            if (_viewingTask is not null)
            {
                // 从「查看已提交任务」切到别的标签页：退出只读态，恢复草稿。
                SetViewingTask(null);
            }
            else
            {
                SaveDraft();
            }
            RestoreDraft();
            UpdateFormState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Switch the platform tab");
        }
    }



    private void SaveDraft()
    {
        if (TextBox_RoomInput is not null)
        {
            _bilibiliDraft = TextBox_RoomInput.Text;
        }
    }



    private void RestoreDraft()
    {
        if (TextBox_RoomInput is not null)
        {
            TextBox_RoomInput.Text = _bilibiliDraft;
        }
    }



   /// <summary>进入 / 退出「查看已提交任务」的只读态。</summary>
    private void SetViewingTask(LiveStreamGrabTask? task)
    {
        if (ReferenceEquals(_viewingTask, task))
        {
            return;
        }
        if (_viewingTask is not null)
        {
            _viewingTask.PropertyChanged -= ViewingTask_PropertyChanged;
        }
        _viewingTask = task;
        if (_viewingTask is not null)
        {
            _viewingTask.PropertyChanged += ViewingTask_PropertyChanged;
        }
    }



    private void ViewingTask_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveStreamGrabTask.Result) or nameof(LiveStreamGrabTask.StateText))
        {
            UpdateFormState();
        }
    }



    private void UpdateFormState()
    {
        if (TextBox_RoomInput is null || Button_StartGrab is null)
        {
            return;
        }
        bool viewing = _viewingTask is not null;
        ViewingTaskVisibility = viewing ? Visibility.Visible : Visibility.Collapsed;
        // 查看任务时直接把输入框换成只读文本：IsReadOnly 仍然能聚焦、看起来像可编辑，
        // 这里干脆把输入框藏起来，避免误以为还能改。
        TextBox_RoomInput.Visibility = viewing ? Visibility.Collapsed : Visibility.Visible;
        // Cookie 是隐私信息，查看任务时整行都不显示。
        Panel_BilibiliCookie.Visibility = viewing ? Visibility.Collapsed : Visibility.Visible;
        TextBox_RoomInput.IsReadOnly = viewing;
        TextBlock_ViewingRoomInput.Visibility = viewing ? Visibility.Visible : Visibility.Collapsed;
        TextBlock_ViewingRoomInput.Text = viewing ? _viewingTask!.RoomInput : "";
        Button_StartGrab.Visibility = viewing ? Visibility.Collapsed : Visibility.Visible;
        if (viewing)
        {
            TextBlock_FormMessage.Text = string.IsNullOrWhiteSpace(_viewingTask!.Result) ? _viewingTask.StateText : _viewingTask.Result;
        }
        else
        {
            TextBlock_FormMessage.Text = "";
        }
    }



    private void Button_StartGrab_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            TextBlock_FormMessage.Text = "";
            if (_claimService.GetCurrentAccountUnavailableReason() is { } reason)
            {
                TextBlock_FormMessage.Text = reason;
                return;
            }
            string input = TextBox_RoomInput.Text.Trim();
            if (!BilibiliLiveClient.TryParseRoomNumber(input, out _))
            {
                TextBlock_FormMessage.Text = Lang.LiveStreamGrabTask_InvalidRoom;
                return;
            }
            SaveBilibiliCookie();
            _service.StartBilibiliTask(input);
            // 任务已经建好，输入框清空方便接着填下一个直播间。
            _bilibiliDraft = "";
            TextBox_RoomInput.Text = "";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Start a bilibili grab task");
            TextBlock_FormMessage.Text = ex.Message;
        }
    }



    private void TaskRow_Tapped(object sender, TappedRoutedEventArgs e)
    {
        try
        {
            if (sender is not FrameworkElement { DataContext: LiveStreamGrabTask task })
            {
                return;
            }

            task.IsConfirmingDelete = false;
            // 记下跳转前当前标签页里没提交的内容，点回标签时可以恢复。
            if (_viewingTask is null && Pivot_Platform.SelectedIndex is 0)
            {
                SaveDraft();
            }
            // 先切到对应平台标签页（会恢复草稿），再进入只读查看。
            if (Pivot_Platform.SelectedIndex is not 0)
            {
                Pivot_Platform.SelectedIndex = 0;
            }
            SetViewingTask(task);
            TextBox_RoomInput.Text = task.RoomInput;
            UpdateFormState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "View a grab task");
        }
    }



    private void TaskAbortButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is FrameworkElement { DataContext: LiveStreamGrabTask task })
            {
                // 第一次点只是进入「确认删除」状态，任务继续跑；再点一次才中止并删除。
                task.IsConfirmingDelete = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Abort a grab task");
        }
    }



    private void TaskDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is FrameworkElement { DataContext: LiveStreamGrabTask task })
            {
                _service.RemoveTask(task);
                if (ReferenceEquals(_viewingTask, task))
                {
                    SetViewingTask(null);
                    TextBox_RoomInput.Text = _bilibiliDraft;
                    UpdateFormState();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remove a grab task");
        }
    }



    #endregion




    /// <summary>
    /// 点 Pivot 标签（包括已经激活的那个）时，如果是“查看已提交任务”的只读态，恢复成可编辑的草稿。
    /// </summary>
    private void Pivot_Platform_Tapped(object sender, TappedRoutedEventArgs e)
    {
        try
        {
            if (e.OriginalSource is not DependencyObject source || !IsInsidePivotHeader(source))
            {
                return;
            }
            if (_viewingTask is null)
            {
                return;
            }
            SetViewingTask(null);
            RestoreDraft();
            UpdateFormState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tap the platform tab");
        }
    }




    private static bool IsInsidePivotHeader(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is Microsoft.UI.Xaml.Controls.Primitives.PivotHeaderItem)
            {
                return true;
            }
            if (current is Microsoft.UI.Xaml.Controls.Pivot)
            {
                return false;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }



    private void TextBox_BilibiliCookie_LostFocus(object sender, RoutedEventArgs e) => SaveBilibiliCookie();



    private void SaveBilibiliCookie()
    {
        try
        {
            string cookie = TextBox_BilibiliCookie.Text.Trim();
            AppConfig.LiveStreamGrabBilibiliCookie = string.IsNullOrWhiteSpace(cookie) ? null : cookie;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Save the bilibili cookie");
        }
    }



    #region 本地图片扫码




    private void Border_DropZone_DragOver(object sender, DragEventArgs e)
    {
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
            }
        }
        catch
        {
        }
    }



    private void Border_DropZone_DragLeave(object sender, DragEventArgs e)
    {
        try
        {
            Border_DropZone.Opacity = 1;
        }
        catch
        {
        }
    }



    private async void Border_DropZone_Drop(object sender, DragEventArgs e)
    {
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            Border_DropZone.Opacity = 1;
            IStorageItem? item = (await e.DataView.GetStorageItemsAsync()).FirstOrDefault();
            if (item is StorageFile { Path: not "" } file)
            {
                await ScanImageFileAsync(file.Path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Drop an image");
            TextBlock_ImageResult.Text = ex.Message;
        }
        finally
        {
            deferral.Complete();
        }
    }



    private async void Border_DropZone_Tapped(object sender, TappedRoutedEventArgs e)
    {
        await ChooseImageAsync();
    }



    private async Task ChooseImageAsync()
    {
        try
        {
            string? path = await FileDialogHelper.PickSingleFileAsync(Content.XamlRoot,
                ("Image", ".png"),
                ("Image", ".jpg"),
                ("Image", ".jpeg"),
                ("Image", ".bmp"),
                ("Image", ".webp"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                await ScanImageFileAsync(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Choose an image");
            TextBlock_ImageResult.Text = ex.Message;
        }
    }



    /// <summary>
    /// 从一张本地图片里识别登录二维码，识别到就立刻用当前通行证确认登录。
    /// 图片只解码到内存，不落盘、不保留。
    /// </summary>
    private async Task ScanImageFileAsync(string path)
    {
        if (_scanningImage)
        {
            return;
        }
        _scanningImage = true;
        try
        {
            TextBlock_ImageResult.Text = "";
            Image_Preview.Source = new BitmapImage(new Uri(path));
            Image_Preview.Visibility = Visibility.Visible;
            using CanvasBitmap bitmap = await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), path);
            byte[] pixels = bitmap.GetPixelBytes();
            int width = (int)bitmap.SizeInPixels.Width;
            int height = (int)bitmap.SizeInPixels.Height;
            bool found = _scanner.TryScanBgra(pixels, width, height, out string? text, out double milliseconds);
            _logger.LogDebug("Scan a local image {path} ({width}x{height}): found {found} in {ms} ms.", path, width, height, found, milliseconds);
            if (!found || string.IsNullOrWhiteSpace(text) || !QrLoginLink.TryParse(text, out QrLoginLink link))
            {
                TextBlock_ImageResult.Text = Lang.LiveStreamGrabWindow_NoQrInImage;
                return;
            }
            if (_claimService.GetCurrentAccountUnavailableReason() is { } reason)
            {
                TextBlock_ImageResult.Text = reason;
                return;
            }
            TextBlock_ImageResult.Text = Lang.LiveStreamGrabTask_Claiming;
            QrClaimResult result = await _claimService.ClaimAsync(link, _cancellation.Token);
            if (result.Success)
            {
                TextBlock_ImageResult.Text = string.Format(Lang.LiveStreamGrabWindow_ClaimSuccess, result.AccountDisplayName ?? "", result.AppName ?? "");
                InAppToast.MainWindow?.Success(Lang.ToolboxSetting_LiveStreamGrab, TextBlock_ImageResult.Text);
            }
            else
            {
                TextBlock_ImageResult.Text = result.Message;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan a local image");
            TextBlock_ImageResult.Text = ex.Message;
        }
        finally
        {
            _scanningImage = false;
        }
    }



    #endregion




}
