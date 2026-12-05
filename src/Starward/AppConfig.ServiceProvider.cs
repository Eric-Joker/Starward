using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Starward.Core.Blackboard;
using Starward.Core.CloudGame;
using Starward.Core.DeviceFp;
using Starward.Core.Gacha.Genshin;
using Starward.Core.Gacha.StarRail;
using Starward.Core.Gacha.ZZZ;
using Starward.Core.GameNotice;
using Starward.Core.GameRecord.BH3;
using Starward.Core.GameRecord.Genshin;
using Starward.Core.GameRecord.Planet;
using Starward.Core.GameRecord.SignIn;
using Starward.Core.GameRecord.StarRail;
using Starward.Core.GameRecord.ZZZ;
using Starward.Core.HoYoPlay;
using Starward.Core.MiyoLive;
using Starward.Core.Passport;
using Starward.Core.SelfQuery;
using Starward.Features.Account;
using Starward.Features.Background;
using Starward.Features.CloudGame;
using Starward.Features.Database;
using Starward.Features.Gacha;
using Starward.Features.Gacha.UIGF;
using Starward.Features.GameAccount;
using Starward.Features.GameInstall;
using Starward.Features.GameLauncher;
using Starward.Features.GameRecord;
using Starward.Features.GameRecord.AutoRefresh;
using Starward.Features.GameRecord.BH3;
using Starward.Features.GameRecord.DailyNote.Notify;
using Starward.Features.GameRecord.SignIn;
using Starward.Features.GameRecord.Genshin;
using Starward.Features.GameRecord.Planet;
using Starward.Features.GameRecord.StarRail;
using Starward.Features.GameRecord.ZZZ;
using Starward.Features.LiveStreamGrab;
using Starward.Features.LiveStreamGrab.Bilibili;
using Starward.Features.LiveStreamGrab.Qr;
using Starward.Features.Passport;
using Starward.Features.PlayTime;
using Starward.Features.RedeemCode;
using Starward.Features.TimeNode;
using Starward.Features.Screenshot;
using Starward.Features.SelfQuery;
using Starward.Features.Update;
using Starward.Features.Widget;
using Starward.GameInstall;
using Starward.GameInstall.HotUpdate;
using Starward.Setup.Core;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using ZiggyCreatures.Caching.Fusion;
using ZiggyCreatures.Caching.Fusion.Serialization.SystemTextJson;

namespace Starward;

public static partial class AppConfig
{

    private static IServiceProvider _serviceProvider;


    private static void BuildServiceProvider()
    {
        if (_serviceProvider == null)
        {
            var logFolder = Path.Combine(CacheFolder, "log");
            Directory.CreateDirectory(logFolder);
            LogFile = Path.Combine(logFolder, $"Starward_{DateTime.Now:yyMMdd}.log");
            Log.Logger = new LoggerConfiguration().WriteTo.File(path: LogFile, shared: true, outputTemplate: $$"""[{Timestamp:HH:mm:ss.fff}] [{Level:u4}] [{{Path.GetFileName(Environment.ProcessPath)}} ({{Environment.ProcessId}})] {SourceContext} {ExtraContext}{NewLine}{Message}{NewLine}{Exception}{NewLine}""")
                                                  .Enrich.FromLogContext()
                                                  .MinimumLevel.Override("ZiggyCreatures.Caching.Fusion", Serilog.Events.LogEventLevel.Error)
                                                  .CreateLogger();
            Log.Information($"Welcome to Starward v{AppVersion}\r\nSystem: {Environment.OSVersion}\r\nCommand Line: {Environment.CommandLine}");


            var sc = new ServiceCollection();

            ConfigServiceCollection(sc);

            _serviceProvider = sc.BuildServiceProvider();
        }
    }


    public static void ConfigServiceCollection(IServiceCollection sc)
    {
        sc.AddLogging(c => c.AddSerilog(Log.Logger));
        sc.AddHttpClient().ConfigureHttpClientDefaults(ConfigDefaultHttpClient);

        sc.AddMemoryCache();
        sc.AddFusionCache().WithDistributedCache(new SqliteCache(), new FusionCacheSystemTextJsonSerializer())
                           .WithDefaultEntryOptions(op =>
                           {
                               op.Duration = TimeSpan.FromMinutes(5);
                               op.EagerRefreshThreshold = 0.1f;
                               op.IsFailSafeEnabled = true;
                               op.FailSafeMaxDuration = TimeSpan.FromDays(90);
                               op.FailSafeThrottleDuration = TimeSpan.FromSeconds(10);
                               op.AllowStaleOnReadOnly = true;
                               op.FactorySoftTimeout = TimeSpan.FromSeconds(5);
                           });

        sc.AddSingleton<HoYoPlayService>();
        sc.AddSingleton<HoYoPlayClient>();
        sc.AddSingleton<HoYoPlayBetaClient>();
        sc.AddSingleton<GameNoticeClient>();
        sc.AddSingleton<BackgroundService>();
        // 好感壁纸（仅绝区零）：启动页背景切换条里的入口与切换游戏时的随机壁纸都取它。
        sc.AddSingleton<FavorWallpaperService>();
        sc.AddSingleton<GameLauncherService>();
        // 自动登录：按启动预设里的米游社账号申请游戏授权票据

        sc.AddSingleton<PlayTimeRecordService>();
        sc.AddSingleton<PlayTimeStatsService>();
        sc.AddSingleton<GameNoticeService>();
        sc.AddSingleton<SetupService>();

        sc.AddSingleton<GenshinGachaClient>();
        sc.AddSingleton<StarRailGachaClient>();
        sc.AddSingleton<ZZZGachaClient>();
        sc.AddSingleton<GenshinGachaService>();
        sc.AddSingleton<StarRailGachaService>();
        sc.AddSingleton<ZZZGachaService>();
        sc.AddSingleton<UIGFGachaService>();
        sc.AddSingleton<GenshinBeyondGachaClient>();
        sc.AddSingleton<GenshinBeyondGachaService>();

        sc.AddSingleton<DeviceFpClient>();
        sc.AddSingleton<HyperionBH3Client>();
        sc.AddSingleton<HoyolabBH3Client>();
        sc.AddSingleton<HyperionGenshinClient>();
        sc.AddSingleton<HoyolabGenshinClient>();
        sc.AddSingleton<HyperionStarRailClient>();
        sc.AddSingleton<HoyolabStarRailClient>();
        sc.AddSingleton<HyperionZZZClient>();
        sc.AddSingleton<HoyolabZZZClient>();
        sc.AddSingleton<HyperionPlanetClient>();
        sc.AddSingleton<HoyolabPlanetClient>();
        sc.AddSingleton<GameRecordRoleService>();
        sc.AddSingleton<GameRecordBH3Service>();
        sc.AddSingleton<GameRecordGenshinService>();
        sc.AddSingleton<GameRecordStarRailService>();
        sc.AddSingleton<GameRecordZZZService>();
        sc.AddSingleton<GameRecordPlanetService>();

        // 每日签到：按区服各一个签到 Client；服务本身无状态，自动签到由托盘窗口在常驻期间驱动。
        sc.AddSingleton<HyperionSignInClient>();
        sc.AddSingleton<HoyolabSignInClient>();
        sc.AddSingleton<SignInService>();
        sc.AddSingleton<AutoSignInService>();

        // 战绩自动更新：常驻循环由托盘窗口驱动，配置面板与错误弹窗直接取服务。
        sc.AddSingleton<AutoRecordRefreshService>();

        sc.AddSingleton<WindowsDeviceFpService>();

        // 实时便笺提醒：常驻检查各账号便笺，达到阈值时发 Windows 系统通知。
        sc.AddSingleton<DailyNoteNotifyService>();

        sc.AddSingleton<PassportClient>();
        sc.AddSingleton<PassportService>();
        // 通行证账号池（账号中心）与短信验证码登录会话。账号池是国服账号的主要存储，
        // 同时向上游 PassportUserInfo 表同步，让 MainView / 自动登录等已有功能继续工作。
        sc.AddSingleton<PassportAccountService>();
        sc.AddSingleton<PassportLoginSession>();

        sc.AddSingleton<SelfQueryClient>();
        sc.AddSingleton<SelfQueryService>();

        sc.AddHttpClient<ReleaseClient>().ConfigStarwardHttpClient();
        sc.AddTransient<UpdateService>();

        sc.AddSingleton<GameInstallService>();
        sc.AddSingleton<GameResourceService>();
        sc.AddSingleton<GameConfigService>();
        sc.AddSingleton<GenshinDispatchClient>();
        sc.AddSingleton<GenshinHotUpdateService>();

        sc.AddSingleton<GameAccountService>();

        sc.AddSingleton<WidgetDataService>();

        sc.AddSingleton<ScreenCaptureService>();

        // 云游戏：钱包查询与每日免费时长自动领取。凭证只从本机云游戏客户端读取，
        // 不经过米游社账号池（见 CloudGameClientCredentialProvider）。
        sc.AddHttpClient<CloudGameClient>().ConfigStarwardHttpClient();
        sc.AddSingleton<CloudGameClientCredentialProvider>();
        sc.AddSingleton<CloudGameWalletService>();
        sc.AddSingleton<AutoCloudGameFreeTimeService>();

        // 首页时间节点与前瞻直播兑换码：启动器右侧的两个按钮各自取用；
        // 百科客户端同时也给后续好感壁纸之类的百科数据用。
        sc.AddSingleton<BlackboardClient>();
        sc.AddSingleton<MiyoLiveClient>();
        sc.AddSingleton<TimeNodeService>();
        sc.AddSingleton<RedeemCodeService>();

        // 直播间抢码：任务宿主、B 站直播接口、扫到二维码后的通行证确认。
        sc.AddSingleton<BilibiliLiveClient>();
        sc.AddSingleton<QrClaimService>();
        sc.AddSingleton<LiveStreamGrabService>();

    }





    public static T GetService<T>() where T : class
    {
        BuildServiceProvider();
        return _serviceProvider.GetRequiredService<T>();
    }

    public static ILogger<T> GetLogger<T>() where T : class
    {
        BuildServiceProvider();
        return _serviceProvider.GetRequiredService<ILogger<T>>();
    }

    public static SqliteConnection CreateDatabaseConnection()
    {
        return DatabaseService.CreateConnection();
    }


    private static void ConfigDefaultHttpClient(this IHttpClientBuilder builder)
    {
        builder.RemoveAllLoggers();
        builder.ConfigureHttpClient(client =>
        {
            client.DefaultRequestHeaders.Clear();
#if DEBUG
            client.DefaultRequestHeaders.Add("User-Agent", $"Starward.Debug/{AppVersion}");
#else
            client.DefaultRequestHeaders.Add("User-Agent", $"Starward/{AppVersion}");
#endif
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
        });
        builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            EnableMultipleHttp2Connections = true,
            EnableMultipleHttp3Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        });
    }


    private static void ConfigStarwardHttpClient(this IHttpClientBuilder builder)
    {
        builder.RemoveAllLoggers();
        builder.ConfigureHttpClient(client =>
        {
            client.DefaultRequestHeaders.Clear();
#if DEBUG
            client.DefaultRequestHeaders.Add("User-Agent", $"Starward.Debug/{AppVersion}");
#else
            client.DefaultRequestHeaders.Add("User-Agent", $"Starward/{AppVersion}");
#endif
            client.DefaultRequestHeaders.Add("X-Sw-Device-Id", DeviceId.ToString());
            client.DefaultRequestHeaders.Add("X-Sw-Session-Id", SessionId.ToString());
            client.DefaultRequestHeaders.Add("X-Sw-App-Version", AppVersion);
            client.DefaultRequestHeaders.Add("X-Sw-App-Type", "Desktop");
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
        });
        builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            EnableMultipleHttp2Connections = true,
            EnableMultipleHttp3Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        });
    }


}
