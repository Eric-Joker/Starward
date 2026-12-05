using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Starward.Features.LiveStreamGrab.Bilibili;
using Starward.Features.LiveStreamGrab.Qr;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace Starward.Features.LiveStreamGrab;

/// <summary>
/// 抢码任务的宿主：任务列表、启动 / 中止 / 删除，以及把后台线程的状态更新切回界面线程。
/// <para>
/// 任务只在抢码窗口打开期间存在（窗口关闭即全部停止），不落盘。
/// </para>
/// </summary>
internal sealed class LiveStreamGrabService
{

    private readonly ILogger<LiveStreamGrabService> _logger;

    private readonly BilibiliLiveClient _bilibiliLiveClient;

    private readonly QrClaimService _claimService;

    private readonly System.Collections.Generic.Dictionary<int, BilibiliGrabSession> _sessions = [];

    private DispatcherQueue? _dispatcherQueue;

    private int _nextTaskId = 1;


    public LiveStreamGrabService(ILogger<LiveStreamGrabService> logger, BilibiliLiveClient bilibiliLiveClient, QrClaimService claimService)
    {
        _logger = logger;
        _bilibiliLiveClient = bilibiliLiveClient;
        _claimService = claimService;
    }



    /// <summary>纵向任务列表。</summary>
    public ObservableCollection<LiveStreamGrabTask> Tasks { get; } = [];



    /// <summary>窗口打开时把界面线程的队列交给服务，任务状态更新据此切回界面线程。</summary>
    public void Attach(DispatcherQueue dispatcherQueue)
    {
        _dispatcherQueue = dispatcherQueue;
    }



    /// <summary>窗口关闭：停掉全部任务并清空列表。</summary>
    public void Detach()
    {
        _dispatcherQueue = null;
        foreach (BilibiliGrabSession session in _sessions.Values.ToArray())
        {
            session.Stop();
        }
        _sessions.Clear();
        Tasks.Clear();
    }



    /// <summary>
    /// 用直播间地址 / 房间号创建一个哔哩哔哩抢码任务。
    /// </summary>
    public LiveStreamGrabTask StartBilibiliTask(string roomInput)
    {
        string input = roomInput.Trim();
        LiveStreamGrabTask task = new()
        {
            Id = _nextTaskId++,
            Platform = LiveStreamGrabPlatform.Bilibili,
            RoomInput = input,
            CreatedAt = DateTimeOffset.Now,
            State = LiveStreamGrabTaskState.Connecting,
            Detail = Lang.LiveStreamGrabTask_Connecting,
        };
        if (_dispatcherQueue is not { } dispatcherQueue)
        {
            throw new InvalidOperationException("The grab window is not attached.");
        }
        Tasks.Add(task);
        BilibiliGrabSession session = new(_logger, dispatcherQueue, _bilibiliLiveClient, _claimService, this, task);
        _sessions[task.Id] = session;
        _ = RunSessionAsync(session, task);
        _logger.LogInformation("Started a bilibili grab task {id} for {input}.", task.Id, input);
        return task;
    }




    /// <summary>
    /// 删除任务行（「确认删除」第二次点击）。
    /// </summary>
    public void RemoveTask(LiveStreamGrabTask task)
    {
        if (_sessions.TryGetValue(task.Id, out BilibiliGrabSession? session))
        {
            session.Stop();
        }
        _sessions.Remove(task.Id);
        Tasks.Remove(task);
        _logger.LogInformation("Removed the grab task {id}.", task.Id);
    }



    /// <summary>把一段界面更新贴到界面线程执行。</summary>
    internal void Post(Action action)
    {
        DispatcherQueue? dispatcherQueue = _dispatcherQueue;
        if (dispatcherQueue is null || dispatcherQueue.HasThreadAccess)
        {
            Invoke();
        }
        else if (!dispatcherQueue.TryEnqueue(Invoke))
        {
            _logger.LogDebug("The grab window is closed, drop a task update.");
        }

        void Invoke()
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Update the grab task state");
            }
        }
    }



    private async Task RunSessionAsync(BilibiliGrabSession session, LiveStreamGrabTask task)
    {
        try
        {
            await session.RunAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Run the grab task {id}", task.Id);
            Post(() =>
            {
                task.State = LiveStreamGrabTaskState.Failed;
                task.Result = ex.Message;
            });
        }
        finally
        {
            _sessions.Remove(task.Id);
        }
    }


}
