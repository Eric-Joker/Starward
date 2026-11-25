using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.GameSelector;
using Starward.Features.GameSetting;
using Starward.Features.Passport;
using Starward.Features.PlayTime;
using Starward.GameInstall;
using Starward.GameInstall.HotUpdate;
using Starward.GameInstall.Model;
using Starward.Helpers;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;

namespace Starward.Features.GameLauncher;

internal partial class GameLauncherService
{
    private readonly ILogger<GameLauncherService> _logger;

    private readonly HoYoPlayService _hoYoPlayService;

    private readonly GameConfigService _gameConfigService;

    private readonly GameResourceService _gameResourceService;

    private readonly PassportService _passportService;

    private readonly PlayTimeRecordService _playTimeRecorderService;

    private readonly GenshinHotUpdateService _genshinHotUpdateService;


    /// <summary>
    /// 同一个游戏的全部区服，用来找出需要与游戏进程所在目录区分的其他区服。
    /// </summary>
    private static readonly string[] GameServers = ["cn", "bilibili", "global"];


    public GameLauncherService(ILogger<GameLauncherService> logger,
                               HoYoPlayService hoYoPlayService,
                               PassportService passportService,
                               GameConfigService gameConfigService,
                               GameResourceService gameResourceService,
                               PlayTimeRecordService playTimeRecorderService,
                               GenshinHotUpdateService genshinHotUpdateService)
    {
        _logger = logger;
        _hoYoPlayService = hoYoPlayService;
        _gameConfigService = gameConfigService;
        _gameResourceService = gameResourceService;
        _passportService = passportService;
        _playTimeRecorderService = playTimeRecorderService;
        _genshinHotUpdateService = genshinHotUpdateService;
    }


    #region Install Path


    /// <summary>
    /// 游戏安装目录，为空时未找到
    /// <para>
    /// 安装目录属于启动预设：预设自己指定了包体就用它，没有就沿用游戏本身的安装目录
    /// （<see cref="GameEntry.InstallPath"/>，0.19 上游的行为）。整个应用只从这一处取安装目录，
    /// 所以切换预设之后，版本检查、更新、修复、卸载、预下载、截图目录、战绩和抽卡的缓存都跟着换包体。
    /// </para>
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public static string? GetGameInstallPath(GameId gameId)
    {
        return GetGameInstallPath(gameId, out _);
    }


    /// <summary>
    /// 游戏安装目录，为空时未找到
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="storageRemoved">可移动存储设备已移除</param>
    /// <returns></returns>
    public static string? GetGameInstallPath(GameId gameId, out bool storageRemoved)
    {
        storageRemoved = false;
        if (GetProfileInstallPath(gameId, out bool profileStorageRemoved) is string profilePath)
        {
            storageRemoved = profileStorageRemoved;
            return profilePath;
        }
        GameEntry? entry = GameEntryService.GetFromId(gameId);
        if (string.IsNullOrWhiteSpace(entry?.InstallPath))
        {
            return null;
        }
        string path = GetFullPathIfRelativePath(entry.InstallPath);
        if (Directory.Exists(path))
        {
            return path;
        }
        else if (entry.Removable)
        {
            storageRemoved = true;
            return path;
        }
        else
        {
            GameEntryService.SetInstallPathNull(gameId);
            return null;
        }
    }


    /// <summary>
    /// 当前预设自己指定的安装目录。返回 <see langword="null"/> 表示这个预设没有自己的包体，
    /// 由调用方回到游戏本身的安装目录。
    /// <para>
    /// 目录已经不在了，并且不在可移动存储设备里时，说明这份包体被删掉了：
    /// 顺手清掉预设里这一项（和上游清 <see cref="GameEntry.InstallPath"/> 的做法一致），
    /// 下次不会再拿着一个不存在的路径。
    /// </para>
    /// </summary>
    /// <param name="gameId">游戏。</param>
    /// <param name="storageRemoved">预设的包体在可移动存储设备里，且设备已移除。</param>
    /// <returns>预设指定的安装目录；没有指定时返回 <see langword="null"/>。</returns>
    private static string? GetProfileInstallPath(GameId gameId, out bool storageRemoved)
    {
        storageRemoved = false;
        try
        {
            GameLaunchProfile profile = GameLaunchProfileStore.GetCurrentProfile(gameId);
            if (string.IsNullOrWhiteSpace(profile.InstallPath))
            {
                return null;
            }
            string path = GetFullPathIfRelativePath(profile.InstallPath);
            if (Directory.Exists(path))
            {
                return path;
            }
            if (profile.InstallPathRemovable)
            {
                storageRemoved = true;
                return path;
            }
            GameLaunchProfileStore.SetCurrentInstallPath(gameId, null, false);
            return null;
        }
        catch
        {
            // 预设读不出来（迁移途中）时按游戏本身的目录处理，不能让游戏变成「未安装」
            return null;
        }
    }



    /// <summary>
    /// 修改游戏安装目录
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="path"></param>
    /// <returns></returns>
    public string? ChangeGameInstallPath(GameId gameId, string? path)
    {
        LauncherConfig? model = _hoYoPlayService.GetLauncherConfig(gameId);
        if (model is null)
        {
            throw new ArgumentNullException($"Cannot get LauncherConfig from GameId ({gameId}).");
        }
        if (Directory.Exists(path))
        {
            path = Path.GetFullPath(path);
            string relativePath = GetRelativePathIfInRemovableStorage(path, out bool removable);
            SetGameInstallPath(gameId, model.Id, relativePath, removable);
            WeakReferenceMessenger.Default.Send(new PinGameIconMessage(gameId, model, true));
        }
        else
        {
            path = null;
            SetGameInstallPath(gameId, model.Id, null, false);
        }
        return path;
    }


    /// <summary>
    /// 写入某个游戏的安装目录。安装目录属于启动预设：默认预设（0.19 上游迁移过来的那一个）的目录
    /// 就是 <see cref="GameEntry"/> 里那份（老版本读得到），其余预设写进预设自己，互不影响。
    /// </summary>
    /// <param name="gameId">游戏。</param>
    /// <param name="launcherId">渠道 ID。</param>
    /// <param name="path">安装目录（可移动存储设备里存相对路径），传空表示清除。</param>
    /// <param name="removable">目录是否在可移动存储设备里。</param>
    public static void SetGameInstallPath(GameId gameId, string launcherId, string? path, bool removable)
    {
        bool defaultProfile;
        try
        {
            defaultProfile = GameLaunchProfileStore.GetCurrentProfile(gameId).IsDefault;
        }
        catch
        {
            // 预设读不出来时按默认预设处理，至少让安装目录能存下来
            defaultProfile = true;
        }
        if (defaultProfile)
        {
            GameEntryService.SetInstallPath(gameId, launcherId, path, removable);
        }
        else
        {
            GameLaunchProfileStore.SetCurrentInstallPath(gameId, path, removable);
        }
    }


    /// <summary>
    /// 如果安装在可移动存储设备中，获取相对路径
    /// </summary>
    /// <param name="path"></param>
    /// <param name="removableStorage"></param>
    /// <returns></returns>
    public static string GetRelativePathIfInRemovableStorage(string path, out bool removableStorage)
    {
        removableStorage = DriveHelper.IsDeviceRemovableOrOnUSB(path);
        if (removableStorage && Path.GetPathRoot(AppConfig.StarwardExecutePath) == Path.GetPathRoot(path))
        {
            path = Path.GetRelativePath(Path.GetDirectoryName(AppConfig.ConfigPath)!, path);
        }
        return path;
    }


    /// <summary>
    /// 如果安装在可移动存储设备中，获取完整路径
    /// </summary>
    /// <param name="path"></param>
    /// <returns></returns>
    public static string GetFullPathIfRelativePath(string path)
    {
        if (Path.IsPathFullyQualified(path))
        {
            return Path.GetFullPath(path);
        }
        else
        {
            return Path.GetFullPath(path, Path.GetDirectoryName(AppConfig.ConfigPath)!);
        }
    }


    #endregion



    #region Game Version


    /// <summary>
    /// 本地游戏版本
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <returns></returns>
    public async Task<Version?> GetLocalGameVersionAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return null;
        }
        return (await GameConfigService.GetGameConfigIniAsync(installPath, cancellation))?.GameVersion;
    }


    /// <summary>
    /// 最新游戏版本
    /// </summary>
    /// <param name="gameBiz"></param>
    /// <returns></returns>
    public async Task<(Version? Latest, Version? Predownload)> GetLatestGameVersionAsync(GameId gameId, CancellationToken cancellation)
    {
        LauncherConfig? launcher = _hoYoPlayService.GetLauncherConfig(gameId);
        GameConfig? config = await _hoYoPlayService.GetGameConfigAsync(gameId, cancellation);
        if (config is null)
        {
            throw new ArgumentOutOfRangeException($"Game config is null ({gameId.Id}, {gameId.GameBiz}).");
        }
        if (config.DefaultDownloadMode is DownloadMode.DOWNLOAD_MODE_FILE)
        {
            GamePackage? package = await _hoYoPlayService.GetGamePackageAsync(gameId, cancellation);
            _ = Version.TryParse(package?.Main.Major?.Version, out Version? latestVersion);
            _ = Version.TryParse(package?.PreDownload.Major?.Version, out Version? predownloadVersion);
            return (latestVersion, predownloadVersion);
        }
        else
        {
            GameBranch? gameBranch = await _hoYoPlayService.GetGameBranchAsync(gameId, cancellation);
            if (gameBranch is null)
            {
                throw new ArgumentOutOfRangeException($"Game branch is null ({gameId.Id}, {gameId.GameBiz}).");
            }
            if (launcher?.IsBeta is true)
            {
                await _hoYoPlayService.GetGameSophonChunkBuildAsync(gameId, gameBranch.Main, null, cancellation);
            }
            _ = Version.TryParse(gameBranch.Main.Tag, out Version? latestVersion);
            _ = Version.TryParse(gameBranch.PreDownload?.Tag, out Version? predownloadVersion);
            return (latestVersion, predownloadVersion);
        }
    }


    /// <summary>
    /// 检查预下载是否完成。
    /// Starward 完成后会在 config.ini 写入 <c>predownload=本地版本,预下载版本,语音</c>；
    /// 官方启动器不写该字段，而是把补丁或安装包按清单落到安装目录，所以还要对照接口里的清单检查磁盘上的文件。
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <param name="cancellation"></param>
    /// <returns></returns>
    public async Task<bool> CheckPreDownloadFinishedAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return false;
        }
        GameConfigIni? config = await GameConfigService.GetGameConfigIniAsync(installPath, cancellation);
        if (config is null)
        {
            return false;
        }
        (_, Version? pre) = await GetLatestGameVersionAsync(gameId, cancellation);
        AudioLanguage language = await _gameConfigService.GetAudioLanguageAsync(gameId, installPath, cancellation);
        if (config.Settings.GetValueOrDefault("predownload") == $"{config.GameVersion},{pre},{language}")
        {
            return true;
        }
        string? localVersion = config.GameVersion?.ToString();
        string? predownloadVersion = pre?.ToString();
        if (string.IsNullOrWhiteSpace(localVersion) || string.IsNullOrWhiteSpace(predownloadVersion))
        {
            return false;
        }
        try
        {
            GameConfig? gameConfig = await _hoYoPlayService.GetGameConfigAsync(gameId, cancellation);
            if (gameConfig is null)
            {
                return false;
            }
            if (gameConfig.DefaultDownloadMode is DownloadMode.DOWNLOAD_MODE_CHUNK or DownloadMode.DOWNLOAD_MODE_LDIFF)
            {
                return await CheckSophonPredownloadFilesAsync(gameId, installPath, localVersion, language, cancellation);
            }
            return await CheckPackagePredownloadFilesAsync(gameId, installPath, localVersion, language, cancellation);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Check predownload files of ({GameBiz})", gameId.GameBiz);
            return false;
        }
    }



    /// <summary>
    /// 对照官方/Starward 落到磁盘上的 Sophon 预下载文件是否已经下完。
    /// Starward 的 ldiff 文件名是补丁 id，官方是 <c>id_md5</c>，统计目录里的文件即可
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <param name="localVersion"></param>
    /// <param name="language"></param>
    /// <param name="cancellation"></param>
    /// <returns></returns>
    private async Task<bool> CheckSophonPredownloadFilesAsync(GameId gameId, string installPath, string localVersion, AudioLanguage language, CancellationToken cancellation)
    {
        GameBranch? branch = await _hoYoPlayService.GetGameBranchAsync(gameId, cancellation);
        GameBranchPackage? pre = branch?.PreDownload;
        if (pre is null)
        {
            return false;
        }
        // 当前版本在 diff_tags 里时官方走 ldiff；不在这里说明不是增量预下载，没必要检测
        if (!pre.DiffTags.Any(x => x == localVersion))
        {
            return false;
        }
        string scenario = await _gameConfigService.GetCategoryScenarioAsync(gameId, installPath, cancellation);
        List<GameSophonPatchManifest> manifests = await _gameResourceService.GetGameSophonPatchManifestsAsync(gameId, pre, installPath, scenario, language, cancellation);
        long expectedBytes = 0;
        int expectedChunks = 0;
        foreach (GameSophonPatchManifest manifest in manifests)
        {
            if (manifest.Stats is not null && manifest.Stats.TryGetValue(localVersion, out GameSophonManifestStats? stats))
            {
                expectedBytes += stats.CompressedSize;
                expectedChunks += stats.ChunkCount;
            }
        }
        if (expectedBytes <= 0 || expectedChunks <= 0)
        {
            return false;
        }
        string ldiff = Path.Join(installPath, "ldiff");
        (long localBytes, int localFiles) = SumPredownloadDirectory(ldiff);
        _logger.LogInformation("Check official predownload of ({GameBiz}): expected {expectedBytes} bytes / {expectedChunks} files, found {localBytes} bytes / {localFiles} files in ldiff.", gameId.GameBiz, expectedBytes, expectedChunks, localBytes, localFiles);
        return localBytes >= expectedBytes && localFiles >= expectedChunks;
    }



    /// <summary>
    /// 压缩包模式下，预下载的压缩包是否都已按大小落在安装目录
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <param name="localVersion"></param>
    /// <param name="language"></param>
    /// <param name="cancellation"></param>
    /// <returns></returns>
    private async Task<bool> CheckPackagePredownloadFilesAsync(GameId gameId, string installPath, string localVersion, AudioLanguage language, CancellationToken cancellation)
    {
        GamePackage? package = await _hoYoPlayService.GetGamePackageAsync(gameId, cancellation);
        if (package?.PreDownload is null)
        {
            return false;
        }
        GamePackageResource? resource = package.PreDownload.Patches?.FirstOrDefault(x => x.Version == localVersion) ?? package.PreDownload.Major;
        if (resource is null)
        {
            return false;
        }
        (List<GamePackageFile> gamePackages, List<GamePackageFile> audioPackages) = GameResourceService.GetDownloadPackageFiles(resource, language);
        List<GamePackageFile> files = [.. gamePackages, .. audioPackages];
        if (files.Count == 0)
        {
            return false;
        }
        foreach (GamePackageFile file in files)
        {
            if (string.IsNullOrWhiteSpace(file.Url))
            {
                return false;
            }
            string path = Path.Join(installPath, GetUrlFileName(file.Url));
            if (!File.Exists(path) || new FileInfo(path).Length != file.Size)
            {
                return false;
            }
        }
        return true;
    }



    /// <summary>
    /// 统计预下载目录中已完成文件的总大小与数量（忽略未下完的 *_tmp）
    /// </summary>
    private static (long Bytes, int Files) SumPredownloadDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return (0, 0);
        }
        long bytes = 0;
        int files = 0;
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            if (file.EndsWith("_tmp", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            bytes += new FileInfo(file).Length;
            files++;
        }
        return (bytes, files);
    }



    /// <summary>
    /// 下载链接里的文件名，去掉查询参数
    /// </summary>
    private static string GetUrlFileName(string url)
    {
        string name = Path.GetFileName(url);
        int i = name.IndexOf('?');
        if (i > 0)
        {
            name = name[..i];
        }
        return name;
    }


    /// <summary>
    /// 检查插件更新
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <param name="cancellation"></param>
    /// <returns></returns>
    public async Task<bool> CheckPluginUpdateAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return false;
        }
        GamePluginRelease? pluginRelease = await _hoYoPlayService.GetGamePluginAsync(gameId, cancellation);
        if (pluginRelease is null)
        {
            return false;
        }
        GameConfigIni? configIni = await GameConfigService.GetGameConfigIniAsync(installPath, cancellation);
        foreach (var item in pluginRelease.Plugins)
        {
            if (item.PluginPackage.Url.Contains("DXSETUP", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string key = $"plugin_{item.PluginId}_version";
            if (configIni?.Settings.GetValueOrDefault(key) == item.Version)
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(item.PluginPackage.Validation))
            {
                return true;
            }
            else if (!await GameResourceService.VerifyPluginAsync(installPath, item.PluginPackage, cancellation))
            {
                return true;
            }
        }
        return false;
    }



    public async Task<bool> CheckGenshinHotUpdateAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        if (gameId.GameBiz.Game is not GameBiz.hk4e || !AppConfig.GetEnableCutsceneManage(gameId))
        {
            return false;
        }
        var launcher = _hoYoPlayService.GetLauncherConfig(gameId);
        if (launcher is null || launcher.IsBeta)
        {
            return false;
        }
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return false;
        }
        return await _genshinHotUpdateService.CheckUpdateAsync(gameId, installPath, cancellation);
    }



    #endregion



    #region Start Game


    /// <summary>
    /// 游戏进程名，带 .exe 扩展名
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public async Task<string> GetGameExeNameAsync(GameId gameId, CancellationToken cancellation)
    {
        string? name = GetGameExeName(gameId);
        if (string.IsNullOrWhiteSpace(name))
        {
            var config = await _hoYoPlayService.GetGameConfigAsync(gameId, cancellation);
            name = config?.ExeFileName;
        }
        return name ?? throw new ArgumentOutOfRangeException($"Unknown game ({gameId.Id}, {gameId.GameBiz}).");
    }


    /// <summary>
    /// 游戏进程名，带 .exe 扩展名
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public static string? GetGameExeName(GameId gameId)
    {
        string? name = gameId.Id switch
        {
            GameId.bh3_cn or GameId.bh3_glb or GameId.bh3_os or GameId.bh3_kr or GameId.bh3_asia or GameId.bh3_jp => "BH3.exe",
            GameId.hk4e_cn or GameId.hk4e_bili => "YuanShen.exe",
            GameId.hk4e_global => "GenshinImpact.exe",
            GameId.hkrpg_cn or GameId.hkrpg_global or GameId.hkrpg_bili => "StarRail.exe",
            GameId.nap_cn or GameId.nap_global or GameId.nap_bili => "ZenlessZoneZero.exe",
            GameId.hyg_cn or GameId.hyg_global => "PetitPlanet.exe",
            _ => null,
        };
        return name;
    }


    /// <summary>
    /// 游戏进程文件是否存在
    /// </summary>
    /// <param name="biz"></param>
    /// <param name="installPath"></param>
    /// <returns></returns>
    public async Task<bool> IsGameExeExistsAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (!string.IsNullOrWhiteSpace(installPath))
        {
            var exe = Path.Join(installPath, await GetGameExeNameAsync(gameId, cancellation));
            return File.Exists(exe);
        }
        return false;
    }


    /// <summary>
    /// 获取游戏进程
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public async Task<Process?> GetGameProcessAsync(GameId gameId, CancellationToken cancellation)
    {
        int currentSessionId = Process.GetCurrentProcess().SessionId;
        var name = (await GetGameExeNameAsync(gameId, cancellation)).Replace(".exe", "");
        // 同一个游戏的区服可能用同一个进程名（hk4e 的国服与 B 服都是 YuanShen.exe），只按进程名会把另一个区服在运行
        // 也算成本区服在运行，所以本区服安装目录里的进程优先，在别的区服安装目录里的直接排除；
        // 其余进程（装在别处、记录里没有安装目录）仍按进程名认，否则游戏明明在运行却会被当成没运行
        Process? fallback = null;
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (process.SessionId != currentSessionId || IsProcessPending(process))
                {
                    continue;
                }
                string? imagePath = ProcessHelper.TryGetProcessImagePath(process);
                if (IsProcessInRecordedInstallPath(gameId, imagePath))
                {
                    return process;
                }
                if (IsProcessInOtherServerInstallPath(gameId, imagePath))
                {
                    // 在别的区服的安装目录里，不是本区服在运行
                    _logger.LogInformation("Game process ({gamePid}, {imagePath}) is in the install path of another server, ignore it ({biz})", process.Id, imagePath, gameId.GameBiz);
                    continue;
                }
                fallback ??= process;
            }
            catch { }
        }
        return fallback;
    }



    /// <summary>
    /// 进程是否运行在该区服记录的安装目录里。同一个游戏可以有多份包体（每个预设一份），
    /// 只要进程在自己任意一份包体里，就算这个游戏在运行。
    /// </summary>
    /// <param name="gameId">区服。</param>
    /// <param name="imagePath">进程的 exe 完整路径。</param>
    /// <returns>记录的安装目录对不上（含没有记录、取不到进程路径）时返回 <see langword="false"/>。</returns>
    private static bool IsProcessInRecordedInstallPath(GameId gameId, string? imagePath)
    {
        string? directory = imagePath is null ? null : Path.GetDirectoryName(imagePath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }
        return GetRecordedInstallPaths(gameId).Contains(Path.TrimEndingDirectorySeparator(directory));
    }



    /// <summary>
    /// 进程是否运行在同一个游戏的其他区服的安装目录里。
    /// </summary>
    /// <param name="gameId">当前区服。</param>
    /// <param name="imagePath">进程的 exe 完整路径。</param>
    /// <returns>在别的区服安装目录里时返回 <see langword="true"/>。</returns>
    private static bool IsProcessInOtherServerInstallPath(GameId gameId, string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return false;
        }
        foreach (string server in GameServers)
        {
            string biz = $"{gameId.GameBiz.Game}_{server}";
            if (biz != gameId.GameBiz && GameId.FromGameBiz(biz) is GameId otherGameId && IsProcessInRecordedInstallPath(otherGameId, imagePath))
            {
                return true;
            }
        }
        return false;
    }



    /// <summary>
    /// 区服记录的所有安装目录（每个预设的、游戏本身记录的），已展开成完整路径并去掉结尾的目录分隔符。
    /// <para>
    /// 目录不存在时不清掉记录，只按记录比较——可移动存储设备拔掉之后重新插上，进程还是原来那个路径。
    /// </para>
    /// </summary>
    /// <param name="gameId">区服。</param>
    /// <returns>没有记录时返回空集合。</returns>
    private static HashSet<string> GetRecordedInstallPaths(GameId gameId)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (GameLaunchProfile profile in GameLaunchProfileStore.GetProfiles(gameId))
            {
                if (!string.IsNullOrWhiteSpace(profile.InstallPath))
                {
                    paths.Add(Path.TrimEndingDirectorySeparator(GetFullPathIfRelativePath(profile.InstallPath)));
                }
            }
        }
        catch { }
        try
        {
            if (GameEntryService.GetFromId(gameId)?.InstallPath is string path && !string.IsNullOrWhiteSpace(path))
            {
                paths.Add(Path.TrimEndingDirectorySeparator(GetFullPathIfRelativePath(path)));
            }
        }
        catch { }
        return paths;
    }


    /// <summary>
    /// 进程是否只是挂起残留，不能再当成游戏正在运行。
    /// 每次调用都读一份系统进程快照（约 2 ms），每秒轮询请用 <see cref="IsProcessEnded"/> 控制读快照的频率。
    /// </summary>
    /// <param name="process">要检查的进程。只取它的 PID，按 PID 另取一份最新快照来读，不改动这个实例的缓存。</param>
    /// <returns>
    /// 线程全部处于挂起等待、一个线程都没有，或读不到线程信息时返回 <see langword="true"/>；
    /// 仍有未挂起的线程时返回 <see langword="false"/>。
    /// </returns>
    public static bool IsProcessPending(Process process)
    {
        try
        {
            // 只看线程状态，不先判 HasExited：以前它为 true 时直接当成正在运行，Alt+F4 后的残留因此每秒被重新认回来；
            // 无权打开进程时它还会抛 Win32Exception。线程信息来自系统进程快照，不需要打开进程。
            // 有任一线程不是挂起等待，说明游戏还在跑；一个线程都没有，或进程已不在快照里（抛异常），都按残留处理。
            // 不能 Refresh 传进来的实例：首页和常驻侧的计时器、RunningGame.WindowHandle 共用同一个 Process，
            // 另一个线程 Refresh 时这边读到被清空的缓存会抛异常，在这里就成了「残留」，正在玩的游戏会被收回。
            using Process snapshot = Process.GetProcessById(process.Id);
            foreach (ProcessThread thread in snapshot.Threads)
            {
                if (thread.ThreadState is not System.Diagnostics.ThreadState.Wait
                    || thread.WaitReason is not ThreadWaitReason.Suspended)
                {
                    return false;
                }
            }
            return true;
        }
        catch { }
        return true;
    }


    /// <summary>
    /// 每秒轮询游戏进程时，每隔多少次才读一次线程快照（计时器周期 1 秒，即约 5 秒一次）。
    /// </summary>
    internal const int ProcessThreadCheckInterval = 5;


    /// <summary>
    /// 游戏进程是否已经结束，供首页按钮与常驻侧每秒轮询共用。
    /// 退出码每次都查（约 0.02 ms）；「只剩挂起线程」的残留要读系统进程快照才看得出来，由调用方按
    /// <see cref="ProcessThreadCheckInterval"/> 的节奏传 <paramref name="checkThreads"/>，这种残留因此最多晚几秒收回。
    /// </summary>
    /// <param name="process">要检查的进程。</param>
    /// <param name="checkThreads">是否同时用 <see cref="IsProcessPending"/> 检查线程状态。</param>
    /// <returns>已退出，或 <paramref name="checkThreads"/> 为 true 且只剩挂起残留时返回 <see langword="true"/>。</returns>
    public static bool IsProcessEnded(Process process, bool checkThreads)
    {
        try
        {
            // 退出后句柄还被占着的残留，HasExited 同样是 true（读的是退出码），这里直接算结束
            if (process.HasExited)
            {
                return true;
            }
        }
        catch
        {
            // 无权打开进程时 HasExited 抛 Win32Exception，只能等下一次线程快照来判断
        }
        return checkThreads && IsProcessPending(process);
    }


    /// <summary>
    /// 启动游戏
    /// </summary>
    /// <returns></returns>
    public async Task<Process?> StartGameAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        const int ERROR_CANCELLED = 0x000004C7;
        try
        {
            if (await GetGameProcessAsync(gameId, cancellation) is Process existingProcess)
            {
                throw new Exception($"Game is running: {existingProcess.ProcessName}.exe ({existingProcess.Id}).");
            }
            string? exe = null, verb = null;
            if (Directory.Exists(installPath))
            {
                var e = Path.Join(installPath, await GetGameExeNameAsync(gameId, cancellation));
                if (File.Exists(e))
                {
                    exe = e;
                }
            }
            // 自定义启动程序、启动参数、自动登录和 DX12 都属于启动预设，先取出该区服当前选中的预设。
            GameLaunchProfile profile = GameLaunchProfileStore.GetCurrentProfile(gameId);
            bool thirdPartyTool = false;
            if (string.IsNullOrWhiteSpace(exe) && profile.EnableThirdPartyTool)
            {
                exe = GetThirdPartyToolPath(gameId);
                if (File.Exists(exe))
                {
                    thirdPartyTool = true;
                    verb = Path.GetExtension(exe) is ".exe" or ".bat" ? "runas" : "";
                }
                else
                {
                    exe = null;
                    SetThirdPartyToolPath(gameId, null);
                    _logger.LogWarning("Third party tool not found: {path}", exe);
                }
            }
            if (string.IsNullOrWhiteSpace(exe))
            {
                var folder = GetGameInstallPath(gameId);
                var name = await GetGameExeNameAsync(gameId, cancellation);
                exe = Path.Join(folder, name);
                verb = "runas";
                if (!File.Exists(exe))
                {
                    _logger.LogWarning("Game exe not found: {path}", exe);
                    throw new FileNotFoundException("Game exe not found", name);
                }
            }

            CancellationToken token = CancellationTokenSource.CreateLinkedTokenSource(cancellation, new CancellationTokenSource(3000).Token).Token;
            var sb = new StringBuilder();
            sb.Append(profile.Argument?.Trim());
            await AppendDX12Async(sb, gameId, token);
            await AppendLoginAuthTicketAsync(sb, gameId, profile, token);
            SetGenshinEnableHDR(gameId);
            string arg = sb.ToString();

            if (!thirdPartyTool && AppConfig.StartGameWithCMD)
            {
                arg = $"""/c start "" /d "{Path.GetDirectoryName(exe)}" "{exe}" {arg}""";
                exe = "cmd.exe";
            }
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arg,
                UseShellExecute = true,
                Verb = verb,
                WorkingDirectory = Path.GetDirectoryName(exe),
            };
            Process? process = Process.Start(info);
            if (process != null)
            {
                if (thirdPartyTool || AppConfig.StartGameWithCMD)
                {
                    // 能跟随启动程序时把它的进程和 exe 路径一并交给记时逻辑：工具还活着就一直等它拉起游戏
                    Process? launcherProcess = null;
                    string? launcherImagePath = null;
                    if (thirdPartyTool && IsThirdPartyToolFollowable(exe))
                    {
                        launcherProcess = process;
                        launcherImagePath = GetThirdPartyToolImagePath(exe, process);
                    }
                    return await _playTimeRecorderService.StartProcessToLogAsync(gameId, launcherProcess, launcherImagePath);
                }
                else
                {
                    await _playTimeRecorderService.StartProcessToLogAsync(gameId, process.Id);
                    return process;
                }
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
        {
            // Operation canceled
            _logger.LogInformation("Start game operation canceled.");
        }
        return null;
    }


    private async Task AppendDX12Async(StringBuilder sb, GameId gameId, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
        {
            return;
        }
        try
        {
            var gameConfig = await _hoYoPlayService.GetGameConfigAsync(gameId, cancellation, softTimeoutOverrite: TimeSpan.FromSeconds(2));
            if (gameConfig?.EnableDxSwitch is true)
            {
                var dxConfig = await _hoYoPlayService.GetDXConfigAsync(gameId, GPUInfoHelper.GetGPUInfos(), cancellation, softTimeoutOverrite: TimeSpan.FromSeconds(2));
                if (dxConfig?.EnableDXSwitch is true)
                {
                    sb.Append(' ');
                    // DX12 属于启动预设：预设里没显式选过（null）时沿用上游按 GameId 记的值
                    bool? enable = GameLaunchProfileStore.GetCurrentProfile(gameId).EnableDX12 ?? AppConfig.GetEnableDX12(gameId);
                    if (dxConfig.AutoMode && enable.HasValue)
                    {
                        sb.Append(enable.Value ? dxConfig.CmdArgs : dxConfig.DX11CmdArgs);
                    }
                    else if (enable.HasValue)
                    {
                        sb.Append(enable.Value ? dxConfig.CmdArgs : dxConfig.DX11CmdArgs);
                    }
                    else
                    {
                        sb.Append(dxConfig.UseDX12ByDefault ? dxConfig.CmdArgs : dxConfig.DX11CmdArgs);
                    }
                }
            }
        }
        catch { }
    }




    /// <summary>
    /// 自定义启动程序是否能按进程跟随。
    /// </summary>
    /// <param name="exe">启动时打开的文件。</param>
    /// <returns>
    /// 可执行文件与批处理返回 <see langword="true"/>（批处理的中转 cmd.exe 只跟随进程）；
    /// <c>.url</c>、<c>.lnk</c> 等由系统转交给浏览器或资源管理器的返回 <see langword="false"/>，跟随它们会一直等下去。
    /// </returns>
    private static bool IsThirdPartyToolFollowable(string? exe)
    {
        string? extension = Path.GetExtension(exe);
        return string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase);
    }




    /// <summary>
    /// 取刚启动的自定义启动程序的 exe 完整路径。单实例程序（如常驻托盘的胡桃工具箱）已在运行时，
    /// 新实例把请求转交给已有实例后马上退出，之后要按此路径找到已有实例继续等它拉起游戏。
    /// </summary>
    /// <param name="exe">启动时打开的文件。</param>
    /// <param name="process">打开后拿到的进程，可为 <see langword="null"/>。</param>
    /// <returns>exe 完整路径；拿不到，或拿到的不是启动程序本身时返回 <see langword="null"/>。</returns>
    private static string? GetThirdPartyToolImagePath(string? exe, Process? process)
    {
        try
        {
            string? path = null;
            if (!string.IsNullOrWhiteSpace(exe) && string.Equals(Path.GetExtension(exe), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                // 进程一退出就读不到路径（实测 QueryFullProcessImageName 返回错误 31），只能趁刚启动时读
                path = process is null ? null : ProcessHelper.TryGetProcessImagePath(process);
                path ??= Path.GetFullPath(exe);
            }
            // Windows 目录下的程序（如批处理转交的 cmd.exe）不代表启动程序本身，随时可能有无关实例在运行，按路径跟随会一直等下去
            string windows = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) + Path.DirectorySeparatorChar;
            if (path is not null && path.StartsWith(windows, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return path;
        }
        catch
        {
            return null;
        }
    }



    private async Task AppendLoginAuthTicketAsync(StringBuilder sb, GameId gameId, GameLaunchProfile profile, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
        {
            return;
        }
        try
        {
            // 全局开关仍是总闸；预设上的开关决定这个预设要不要自动登录。
            // 登录用哪个账号由账号中心决定（当前通行证账号），这里只负责换票。
            if (AppConfig.AuthLoginGameByPassportAccount && profile.EnableAuthTicketLogin)
            {
                string? ticket = await _passportService.CreateAuthTicketAsync(gameId, cancellation);
                if (!string.IsNullOrWhiteSpace(ticket))
                {
                    sb.Append($" login_auth_ticket={ticket}");
                    if (AppConfig.IsAppInRemovableStorage)
                    {
                        sb.Append(" login_storage_type=session");
                    }
                    else
                    {
                        sb.Append(" login_storage_type=local");
                    }
                    if (gameId.GameBiz.IsGlobalServer())
                    {
                        sb.Append(" login_third_party=email");
                    }
                }
            }
        }
        catch { }
    }


    private void SetGenshinEnableHDR(GameId gameId)
    {
        if (gameId.GameBiz.Game is GameBiz.hk4e)
        {
            GameSettingService.SetGenshinEnableHDR(gameId.GameBiz, AppConfig.EnableGenshinHDR);
        }
    }


    #endregion



    #region Third Party Tool


    /// <summary>
    /// 获取第三方工具路径
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public static string? GetThirdPartyToolPath(GameId gameId)
    {
        // 自定义启动程序路径属于启动预设：先读当前预设，没记过时回退到上游按 GameId 记的旧键
        GameLaunchProfile? profile = TryGetCurrentProfile(gameId);
        string? path = profile?.ThirdPartyToolPath ?? AppConfig.GetThirdPartyToolPath(gameId);
        if (!string.IsNullOrWhiteSpace(path))
        {
            path = GetFullPathIfRelativePath(path);
        }
        if (File.Exists(path))
        {
            return path;
        }
        else
        {
            SetProfileThirdPartyToolPath(gameId, null);
            AppConfig.SetThirdPartyToolPath(gameId, null);
            return null;
        }
    }


    /// <summary>
    /// 取当前预设；预设存储在极早期（数据库未就绪）可能拿不到，调用方需要能接受 null。
    /// </summary>
    private static GameLaunchProfile? TryGetCurrentProfile(GameId gameId)
    {
        try
        {
            return GameLaunchProfileStore.GetCurrentProfile(gameId);
        }
        catch
        {
            return null;
        }
    }


    private static void SetProfileThirdPartyToolPath(GameId gameId, string? relativePath)
    {
        try
        {
            GameLaunchProfile profile = GameLaunchProfileStore.GetCurrentProfile(gameId);
            profile.ThirdPartyToolPath = relativePath;
            GameLaunchProfileStore.Save(gameId);
        }
        catch
        {
            // 预设存储不可用时只影响这一项，不影响调用方
        }
    }


    /// <summary>
    /// 设置第三方工具路径
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="path"></param>
    /// <returns></returns>
    public static string? SetThirdPartyToolPath(GameId gameId, string? path)
    {
        if (File.Exists(path))
        {
            path = Path.GetFullPath(path);
            string relativePath = GetRelativePathIfInRemovableStorage(path, out bool removable);
            // 自定义启动程序路径属于启动预设：写当前预设，同时保留旧键供降级 / 回退使用
            SetProfileThirdPartyToolPath(gameId, relativePath);
            AppConfig.SetThirdPartyToolPath(gameId, relativePath);
        }
        else
        {
            path = null;
            SetProfileThirdPartyToolPath(gameId, null);
            AppConfig.SetThirdPartyToolPath(gameId, null);
        }
        return path;
    }


    #endregion



    #region Free Planet Clip Cursor


    private static SemaphoreSlim _planetClipCursorSemaphoreSlim = new(1, 1);


    public static bool AutoFreePlanetClipCursor { get; set; } = AppConfig.FreePlanetClipCursor;


    public static async void FreePlanetClipCursor()
    {
        if (!_planetClipCursorSemaphoreSlim.Wait(0))
        {
            return;
        }
        try
        {
            var ps = Process.GetProcessesByName("PetitPlanet");
            if (ps.Length is 0)
            {
                return;
            }
            var p = ps[0];
            while (AutoFreePlanetClipCursor && !p.HasExited)
            {
                if (User32.GetForegroundWindow() == p.MainWindowHandle && User32.GetClipCursor(out var rect))
                {
                    if (rect.Width > 0 && rect.Height > 0)
                    {
                        User32.ClipCursor(null);
                    }
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }
        finally
        {
            _planetClipCursorSemaphoreSlim.Release();
        }
    }



    #endregion



}
