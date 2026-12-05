using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using System;

namespace Starward.Features.LiveStreamGrab;

/// <summary>抢码支持的直播平台。目前只有哔哩哔哩，以后可以加抖音等。</summary>
public enum LiveStreamGrabPlatform
{
    Bilibili,
}


/// <summary>抢码任务状态。</summary>
public enum LiveStreamGrabTaskState
{
    /// <summary>直播间没开播，等开播。</summary>
    WaitingForLive,

    /// <summary>正在连接直播流。</summary>
    Connecting,

    /// <summary>已连接，正在识别画面里的二维码。</summary>
    Watching,

    /// <summary>识别到二维码，正在抢占并确认授权。</summary>
    Claiming,

    /// <summary>抢到并确认成功。</summary>
    Claimed,

    /// <summary>被用户中止。</summary>
    Aborted,

    /// <summary>出错停止。</summary>
    Failed,
}



/// <summary>
/// 一条抢码任务。由直播平台标签页提交，显示在右侧纵向任务列表里。
/// </summary>
public sealed partial class LiveStreamGrabTask : ObservableObject
{

    public int Id { get; set; }

    public LiveStreamGrabPlatform Platform { get; set; }

    /// <summary>提交任务时填写的直播间地址或房间号（只读展示用）。</summary>
    public string RoomInput { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>平台侧的真实房间号，解析出来后显示。</summary>
    public long RoomId { get; set => SetProperty(ref field, value); }

    public string RoomTitle { get; set => SetProperty(ref field, value); } = "";

    public LiveStreamGrabTaskState State
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    /// <summary>任务行第二行的运行状态，例如分辨率和处理帧数。</summary>
    public string Detail { get; set => SetProperty(ref field, value); } = "";

    /// <summary>成功 / 失败的结论。</summary>
    public string Result
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(ResultVisibility));
            }
        }
    } = "";

    /// <summary>画质 / 登录相关的提示，例如没登录 B 站只能拿到 720P。</summary>
    public string Warning
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(WarningVisibility));
            }
        }
    } = "";


    /// <summary>点过一次删除按钮，进入「确认删除」状态；再点一次才真的删除。</summary>
    public bool IsConfirmingDelete
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(DeleteButtonVisibility));
                OnPropertyChanged(nameof(ConfirmDeleteButtonVisibility));
            }
        }
    }


    public string PlatformName => Platform switch
    {
        LiveStreamGrabPlatform.Bilibili => Lang.LiveStreamGrabWindow_PlatformBilibili,
        _ => "",
    };


    public string StateText => State switch
    {
        LiveStreamGrabTaskState.WaitingForLive => Lang.LiveStreamGrabTask_WaitingForLive,
        LiveStreamGrabTaskState.Connecting => Lang.LiveStreamGrabTask_Connecting,
        LiveStreamGrabTaskState.Watching => Lang.LiveStreamGrabTask_Watching,
        LiveStreamGrabTaskState.Claiming => Lang.LiveStreamGrabTask_Claiming,
        LiveStreamGrabTaskState.Claimed => Lang.LiveStreamGrabTask_Claimed,
        LiveStreamGrabTaskState.Aborted => Lang.LiveStreamGrabTask_Aborted,
        LiveStreamGrabTaskState.Failed => Lang.LiveStreamGrabTask_Failed,
        _ => "",
    };


    public string CreatedTimeText => CreatedAt.LocalDateTime.ToString("HH:mm:ss");


    public Visibility DeleteButtonVisibility => IsConfirmingDelete ? Visibility.Collapsed : Visibility.Visible;


    public Visibility ConfirmDeleteButtonVisibility => IsConfirmingDelete ? Visibility.Visible : Visibility.Collapsed;


    public Visibility ResultVisibility => string.IsNullOrWhiteSpace(Result) ? Visibility.Collapsed : Visibility.Visible;


    public Visibility WarningVisibility => string.IsNullOrWhiteSpace(Warning) ? Visibility.Collapsed : Visibility.Visible;

}
