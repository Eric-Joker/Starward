using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.Background;
using Starward.Features.Database;
using Starward.Features.GameSelector;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Starward.Features.GameLauncher;

/// <summary>
/// 启动预设的读写入口。每个游戏一份有序的预设列表，序列化成 JSON 存在 Setting 表的单个键里。
/// <para>
/// 预设按「游戏入口」归属，键名是 <c>launch_profiles_{归属}</c>。官方内置渠道（官方、B 服等）一个区服的
/// 所有 GameId 共用一份，归属就是 <see cref="GameBiz"/>，键名和以前的版本完全一样；用户自己添加的渠道
/// （测试服等）除了区服还要区分是哪个 GameId，归属是 <see cref="GameId"/>，见 <see cref="GetProfilesScope"/>。
/// 同一个区服可能同时有正式服和测试服两个渠道（国服绝区零的 biz 都是 nap_cn），不分开的话新渠道会直接
/// 沿用正式服的预设列表。
/// </para>
/// <para>
/// 每个归属还记一个 <c>current_launch_profile_{归属}</c>，保存当前选中的预设（内部名），
/// 见 <see cref="GetCurrentProfileId"/>。
/// </para>
/// <para>
/// 迁移规则：读取时如果新键不存在（或内容为空、解析失败、解析出空列表），
/// 就用 0.19 上游的单一配置（按 GameId 存的 <c>StartArgument</c>、<c>EnableThirdPartyTool</c>、
/// <c>ThirdPartyToolPath</c>、<c>EnableDX12</c>、<c>CustomBg</c>、<c>Bg</c>，以及全局的
/// 自动登录 / 显示游戏公告开关）造出第一个预设 <see cref="GameLaunchProfile.DefaultId"/> 并写回新键。
/// 旧键不会被删除，降级回旧版本时仍然可用。
/// </para>

/// </summary>
public static class GameLaunchProfileStore
{

    /// <summary>预设列表（JSON）的设置键前缀。</summary>
    public const string ProfilesKeyPrefix = "launch_profiles_";


    /// <summary>当前预设（内部名）的设置键前缀。</summary>
    private const string CurrentProfileKeyPrefix = "current_launch_profile_";


    private static readonly Dictionary<string, List<GameLaunchProfile>> _cache = new(StringComparer.Ordinal);

    private static readonly object _lock = new();


    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = AppConfig.JsonSerializerOptions.Encoder,
    };


    private static string ProfilesKey(GameId gameId) => $"{ProfilesKeyPrefix}{GetProfilesScope(gameId)}";


    private static string CurrentProfileKey(GameId gameId) => $"{CurrentProfileKeyPrefix}{GetProfilesScope(gameId)}";



    /// <summary>
    /// 预设的归属：官方内置渠道按区服共用一个列表，用户自己添加的渠道按游戏各用一个列表。
    /// 归属直接拼进设置键：<c>launch_profiles_{归属}</c> 和 <c>current_launch_profile_{归属}</c>。
    /// </summary>
    /// <param name="gameId">游戏。</param>
    /// <returns>设置键里用的归属字符串。</returns>
    private static string GetProfilesScope(GameId gameId)
    {
        return IsIndependentChannel(gameId) ? gameId.Id : gameId.GameBiz.Value;
    }



    /// <summary>
    /// 这个游戏是不是来自用户自己添加的渠道。
    /// <para>
    /// 内置渠道（官方、B 服等）一个区服的 GameId 和预设由游戏本身决定，沿用区服级的键；自己添加的渠道
    /// （测试服等）可能和正式服共用一个 biz，甚至以后改个参数就是另一个包体，只能按 GameId 分开存。
    /// 渠道是否可编辑正好就是「是不是用户自己添加的」的判断依据，见 <see cref="LauncherConfigModel.Editable"/>。
    /// </para>
    /// </summary>
    /// <param name="gameId">游戏。</param>
    /// <returns>来自自己添加的渠道时返回 <see langword="true"/>。</returns>
    private static bool IsIndependentChannel(GameId gameId)
    {
        try
        {
            string? launcherId = GameEntryService.GetFromId(gameId)?.LauncherId;
            return LauncherConfigModel.FromId(launcherId)?.Editable is true;
        }
        catch
        {
            // 数据库 / 渠道配置读不到时按内置渠道处理：至少能读到已有的预设，不会多出一份空列表
            return false;
        }
    }




    /// <summary>
    /// 该游戏的全部预设，至少一个。返回的列表是缓存里的活对象，界面可以直接改。
    /// </summary>
    public static List<GameLaunchProfile> GetProfiles(GameId gameId)
    {
        string scope = GetProfilesScope(gameId);
        lock (_lock)
        {
            if (_cache.TryGetValue(scope, out List<GameLaunchProfile>? cached) && cached is not null)
            {
                return cached;
            }
            // 先进缓存一份**空列表**，再读存储 / 迁移旧配置：迁移过程中任何回调到这里
            // 看到的是「这个归属还没有预设」，不会把半成品当成已有数据。
            var profiles = new List<GameLaunchProfile>();
            _cache[scope] = profiles;
            LoadInto(gameId, profiles);
            Normalize(profiles);
            ResetMisSeededDX12(gameId, profiles);
            Save(gameId, profiles);
            // 预设是这些配置唯一的 owner：写回成功后把旧键里的同份数据删掉（只在第一次读取该游戏时执行）。
            DeleteLegacySettings(gameId);
            return profiles;
        }
    }



    /// <summary>该游戏的第一个预设，也就是旧配置迁移过来的那个。</summary>
    public static GameLaunchProfile GetFirstProfile(GameId gameId)
    {
        return GetProfiles(gameId)[0];
    }



    /// <summary>按内部名取预设，找不到时返回 null。</summary>
    public static GameLaunchProfile? GetProfile(GameId gameId, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        return GetProfiles(gameId).FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
    }



    /// <summary>当前选中的预设。内部名不存在时退回第一个预设。</summary>
    public static GameLaunchProfile GetCurrentProfile(GameId gameId)
    {
        var profiles = GetProfiles(gameId);
        string? id = GetCurrentProfileId(gameId);
        return profiles.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal)) ?? profiles[0];
    }



    /// <summary>当前选中的预设的内部名，没记过时返回 null。</summary>
    /// <param name="gameId">游戏。</param>
    public static string? GetCurrentProfileId(GameId gameId)
    {
        try
        {
            return AppConfig.GetValue<string>(default, CurrentProfileKey(gameId));
        }
        catch
        {
            return null;
        }
    }



    /// <summary>记下当前选中的预设的内部名。</summary>
    /// <param name="gameId">游戏。</param>
    /// <param name="id">预设内部名。</param>
    public static void SetCurrentProfileId(GameId gameId, string? id)
    {
        try
        {
            AppConfig.SetValue(id, CurrentProfileKey(gameId));
        }
        catch
        {
            // 设置写不进去时不影响运行，下次切换预设会再试一次
        }
    }



    /// <summary>
    /// 改当前预设的游戏安装目录并持久化。传空表示这个预设不再单独指定目录，回到游戏本身的安装目录。
    /// <para>
    /// 默认预设（0.19 上游迁移过来的那一个）不走这里：它的目录就是 <see cref="GameEntry"/> 里那份，
    /// 由 <see cref="GameLauncherService.ChangeGameInstallPath"/> 分流。
    /// </para>
    /// </summary>
    /// <param name="gameId">游戏。</param>
    /// <param name="path">安装目录（原始值，可移动存储设备里存相对路径）。</param>
    /// <param name="removable">目录是否在可移动存储设备里。</param>
    public static void SetCurrentInstallPath(GameId gameId, string? path, bool removable)
    {
        GameLaunchProfile profile = GetCurrentProfile(gameId);
        profile.InstallPath = string.IsNullOrWhiteSpace(path) ? null : path;
        profile.InstallPathRemovable = !string.IsNullOrWhiteSpace(path) && removable;
        Save(gameId);
    }



    /// <summary>
    /// 游戏本身的安装目录（<see cref="GameEntry"/> 里那份）。预设没有自己的目录时用它。
    /// </summary>
    /// <param name="gameId">游戏。</param>
    /// <returns>没有记录时返回 <see langword="null"/>。</returns>
    private static string? GetGameEntryInstallPath(GameId gameId)
    {
        try
        {
            return GameEntryService.GetFromId(gameId)?.InstallPath;
        }
        catch
        {
            return null;
        }
    }



    /// <summary>
    /// 两个预设实际使用的游戏安装目录是否不同。没有自己的目录时都落到游戏本身的目录，所以先折算再比。
    /// 切换预设之后目录变了，要广播 <see cref="GameInstallPathChangedMessage"/> 让启动器按新包体重新检查版本。
    /// </summary>
    private static bool InstallPathDiffers(GameId gameId, GameLaunchProfile a, GameLaunchProfile b)
    {
        string? fallback = GetGameEntryInstallPath(gameId);
        return !string.Equals(a.InstallPath ?? fallback, b.InstallPath ?? fallback, StringComparison.Ordinal);
    }



    /// <summary>
    /// 当前预设保存的官方背景文件名（没有时返回 null）。背景属于启动预设，
    /// 0.19 上游按 GameId 存在设置表里的 <c>Bg</c> 只作为迁移前的旧数据，不参与运行时读写。
    /// </summary>
    public static string? GetCurrentBackground(GameId gameId)
    {
        try
        {
            return GetCurrentProfile(gameId).Bg;
        }
        catch
        {
            return null;
        }
    }



    /// <summary>写当前预设的背景文件名。</summary>
    public static void SetCurrentBackground(GameId gameId, string? name)
    {
        try
        {
            GetCurrentProfile(gameId).Bg = name;
            Save(gameId);
        }
        catch
        {
            // 预设存储不可用时只影响背景，不影响调用方。
        }
    }



    /// <summary>当前预设保存的自定义背景文件名（没有时返回 null）。</summary>
    public static string? GetCurrentCustomBackground(GameId gameId)
    {
        try
        {
            return GetCurrentProfile(gameId).CustomBg;
        }
        catch
        {
            return null;
        }
    }



    /// <summary>当前预设的自定义背景开关。</summary>
    public static bool GetCurrentEnableCustomBackground(GameId gameId)
    {
        try
        {
            return GetCurrentProfile(gameId).EnableCustomBg;
        }
        catch
        {
            return false;
        }
    }



    /// <summary>
    /// 设置 / 清除当前预设的自定义背景。设置成功后同时打开自定义背景开关、并把当前背景换成这一张；
    /// 清除时只清文件名，开关保持原样（和原来的行为一致）。
    /// </summary>
    public static void SetCurrentCustomBackground(GameId gameId, string? name)
    {
        try
        {
            GameLaunchProfile profile = GetCurrentProfile(gameId);
            profile.CustomBg = name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                profile.EnableCustomBg = true;
                profile.Bg = name;
            }
            Save(gameId);
        }
        catch
        {
            // 预设存储不可用时只影响背景，不影响调用方。
        }
    }




    /// <summary>
    /// 预设已经保存到设置键之后，把同一份数据在旧键里的副本删掉：
    /// 0.19 上游按 GameId 存的单套启动配置、main 的全局自定义背景开关。
    /// <para>
    /// 这些配置现在只有启动预设一个 owner：旧键只在迁移时读一次，之后不再写，
    /// 留着第二份的话两边迟早会对不上（改预设不会改旧键）。
    /// </para>
    /// <para>
    /// 只处理内置渠道：自己添加的渠道按游戏单独存预设，不会播种区服级的旧键，
    /// 不能替正式服把它们删掉。
    /// </para>
    /// </summary>
    private static void DeleteLegacySettings(GameId gameId)
    {
        if (IsIndependentChannel(gameId))
        {
            return;
        }
        GameBiz gameBiz = gameId.GameBiz;
        try
        {
            // 按区服删：崩坏三国际服一个区服对应多个 GameId（不同地区），旧配置只迁标准那个，
            // 其余地区的旧值不会再被读到，留着只会是永远不同步的第二份。
            DatabaseService.DeleteSettingsForGameBiz(gameBiz,
                "StartArgument",
                "EnableThirdPartyTool",
                "ThirdPartyToolPath",
                "EnableDX12",
                "CustomBg",
                "Bg",
                "EnableCustomBg",
                "UsePopupWindow");
            if (!string.IsNullOrWhiteSpace(gameBiz.Value))
            {
                DatabaseService.DeleteSettings($"enable_custom_bg_{gameBiz.Value}");
            }
        }
        catch
        {
            // 旧键清理失败不影响预设本身，下次读取还会再试。
        }
    }



    /// <summary>
    /// 选中某个预设并保存。内部名不存在时不做任何事。
    /// <para>
    /// 背景（壁纸类型）已经属于预设：切换后如果该预设保存的背景与切换前**确实不同**，
    /// 才广播一次 <see cref="BackgroundChangedMessage"/> 让背景跟着换；相同就不发，
    /// 避免无谓地重新加载背景（换一张同款背景会闪一下）。
    /// </para>
    /// <para>
    /// 是否显示游戏公告也属于预设：切换后确实不同才广播
    /// <see cref="GameAnnouncementSettingChangedMessage"/>，让公告栏跟着显示 / 收起。
    /// </para>
    /// <para>
    /// 游戏安装目录也属于预设：切换后实际使用的目录不同才广播
    /// <see cref="GameInstallPathChangedMessage"/>，让启动器按新包体重新检查版本和安装状态。
    /// </para>
    /// </summary>
    public static bool SetCurrentProfile(GameId gameId, string id)
    {
        if (GetProfile(gameId, id) is not GameLaunchProfile profile)
        {
            return false;
        }
        GameLaunchProfile oldProfile = GetCurrentProfile(gameId);
        SetCurrentProfileId(gameId, id);
        if (InstallPathDiffers(gameId, oldProfile, profile))
        {
            // 安装目录也属于预设：换预设就是换包体，启动器要按新包体的版本、安装状态重新检查一遍
            WeakReferenceMessenger.Default.Send(new GameInstallPathChangedMessage());
        }
        if (BackgroundDiffers(oldProfile, profile))
        {
            RequestBackgroundRefresh();
        }
        if (AnnouncementDiffers(oldProfile, profile))
        {
            WeakReferenceMessenger.Default.Send(new GameAnnouncementSettingChangedMessage());
        }
        return true;
    }



    /// <summary>
    /// 让启动器背景按当前预设重新加载。0.19 上游没有「背景变了」的消息，
    /// 背景刷新统一走 <see cref="AppBackground.UpdateBackgroundAsync"/>，这里直接调它。
    /// </summary>
    private static void RequestBackgroundRefresh()
    {
        try
        {
            if (AppBackground.Current is not null)
            {
                _ = AppBackground.Current.UpdateBackgroundAsync();
            }
        }
        catch
        {
            // 背景刷新失败不影响预设切换
        }
    }



    /// <summary>
    /// 两个预设的"背景相关配置"是否不同。只看这三项：正在使用的背景文件、
    /// 自定义背景文件、是否启用自定义背景——它们决定画面显示哪张图。
    /// </summary>
    private static bool BackgroundDiffers(GameLaunchProfile a, GameLaunchProfile b)
    {
        return !string.Equals(a.Bg, b.Bg, StringComparison.Ordinal)
            || !string.Equals(a.CustomBg, b.CustomBg, StringComparison.Ordinal)
            || a.EnableCustomBg != b.EnableCustomBg;
    }



    /// <summary>
    /// 两个预设的"是否显示游戏公告"是否不同。null 表示跟随全局开关，所以先按全局值折算成实际取值再比。
    /// </summary>
    private static bool AnnouncementDiffers(GameLaunchProfile a, GameLaunchProfile b)
    {
        return (a.EnableBannerAndPost ?? AppConfig.EnableBannerAndPost)
            != (b.EnableBannerAndPost ?? AppConfig.EnableBannerAndPost);
    }



    /// <summary>
    /// 新增预设并返回它。新预设继承当前预设的配置（启动参数、DX12、自定义启动程序、背景等）。
    /// <para>
    /// 默认名序号由 <see cref="Normalize"/> 分配一个当前没被占用的最小号（通常是最后一个号 +1，
    /// 删过预设时空出来的号会被复用），新预设从此有自己的名字，不再由位置决定。
    /// </para>
    /// </summary>
    public static GameLaunchProfile AddProfile(GameId gameId)
    {
        var profiles = GetProfiles(gameId);
        GameLaunchProfile current = GetCurrentProfile(gameId);
        var profile = new GameLaunchProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Argument = null,
            EnableAuthTicketLogin = true,
            EnableDX12 = null,
            EnableThirdPartyTool = false,
            ThirdPartyToolPath = null,
            CustomBg = null,
            EnableCustomBg = false,
            Bg = null,
            // 显示游戏公告：不在初始化里定值，让还没改过这一项的预设继续跟随全局开关。
            EnableBannerAndPost = null,
        };
        profile.CopyFrom(current);
        profiles.Add(profile);
        Normalize(profiles);
        Save(gameId, profiles);
        // 新预设立即成为当前预设：调用方随后按「新增了哪个预设」把界面切过去。
        SetCurrentProfileId(gameId, profile.Id);
        return profile;
    }



    /// <summary>
    /// 重命名预设。名称为空白时清除自定义名称，回到该预设自己的默认名「预设 N」——
    /// 这里的 N 是它创建时分配（<see cref="GameLaunchProfile.Number"/>）的号，不是当前位置，
    /// 所以重命名和拖动排序互不影响。
    /// </summary>
    public static void RenameProfile(GameId gameId, string id, string? name)
    {
        if (GetProfile(gameId, id) is not GameLaunchProfile profile)
        {
            return;
        }
        profile.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        Save(gameId, GetProfiles(gameId));
    }



    /// <summary>
    /// 把预设从 <paramref name="oldIndex"/> 移到 <paramref name="newIndex"/>，顺序立即持久化。
    /// </summary>
    public static void MoveProfile(GameId gameId, int oldIndex, int newIndex)
    {
        var profiles = GetProfiles(gameId);
        if (oldIndex < 0 || oldIndex >= profiles.Count || newIndex < 0 || newIndex >= profiles.Count || oldIndex == newIndex)
        {
            return;
        }
        GameLaunchProfile profile = profiles[oldIndex];
        profiles.RemoveAt(oldIndex);
        profiles.Insert(newIndex, profile);
        Normalize(profiles);
        Save(gameId, profiles);
    }



    /// <summary>
    /// 删除预设，用于预设编辑窗口。
    /// <para>
    /// 内部名不存在时什么都不做。每个游戏至少要留一个预设，剩下的最后一个不允许删除，返回 null。
    /// 删掉的是当前选中的预设时，把当前预设挪到剩下的第一个并立即保存，界面不会停在一个已经消失的预设上。
    /// </para>
    /// </summary>
    /// <returns>删除成功时返回删除后的当前预设，被拒绝时返回 null。</returns>
    public static GameLaunchProfile? RemoveProfile(GameId gameId, string id)
    {
        var profiles = GetProfiles(gameId);
        if (profiles.Count <= 1)
        {
            return null;
        }
        if (GetProfile(gameId, id) is not GameLaunchProfile profile)
        {
            return null;
        }
        profiles.Remove(profile);
        Normalize(profiles);
        Save(gameId, profiles);
        if (string.Equals(profile.Id, GetCurrentProfileId(gameId), StringComparison.Ordinal))
        {
            // 删掉的是当前预设：挪到剩下的第一个并写进设置，否则下次读到的还是这个已经不存在的内部名。
            SetCurrentProfileId(gameId, profiles[0].Id);
            // 背景也属于预设：换到第一个预设之后如果背景不一样，同样要让画面跟着换。
            if (BackgroundDiffers(profile, profiles[0]))
            {
                RequestBackgroundRefresh();
            }
            // 显示游戏公告也属于预设：换过去之后公告栏的显隐要跟着变。
            if (AnnouncementDiffers(profile, profiles[0]))
            {
                WeakReferenceMessenger.Default.Send(new GameAnnouncementSettingChangedMessage());
            }
            // 安装目录也属于预设：换过去之后用的可能是另一份包体，启动器要重新检查版本。
            if (InstallPathDiffers(gameId, profile, profiles[0]))
            {
                WeakReferenceMessenger.Default.Send(new GameInstallPathChangedMessage());
            }
        }
        return GetCurrentProfile(gameId);
    }



    /// <summary>
    /// 预设的内容改变后持久化。启动参数等值都是界面直接改对象属性，改完调用这个方法。
    /// </summary>
    public static void Save(GameId gameId)
    {
        Save(gameId, GetProfiles(gameId));
    }



    /// <summary>
    /// 兜底：任何情况下都保证该游戏至少有一个预设。读取路径已经保证，这里只用于界面刷新前再确认一次。
    /// </summary>
    public static void EnsureProfiles(GameId gameId)
    {
        GetProfiles(gameId);
    }




    #region 内部实现


    /// <summary>
    /// 从设置里读出预设列表写进 <paramref name="list"/>。新键不存在（或内容为空、解析失败、
    /// 解析出空列表）时，用 0.19 上游的单套配置造出第一个预设，保证老用户升级后设置不变。
    /// </summary>
    private static void LoadInto(GameId gameId, List<GameLaunchProfile> list)
    {
        List<GameLaunchProfile>? stored = null;
        try
        {
            string? json = AppConfig.GetValue<string>(null, ProfilesKey(gameId));
            if (!string.IsNullOrWhiteSpace(json))
            {
                stored = JsonSerializer.Deserialize<List<GameLaunchProfile>>(json, _jsonOptions);
            }
        }
        catch
        {
            stored = null;
        }
        stored?.RemoveAll(x => x is null);
        if (stored is { Count: > 0 })
        {
            list.Clear();
            list.AddRange(stored);
            return;
        }
        // 0.19 上游（Scighost:main）的单套配置迁移成这个游戏的第一个预设，也就是「预设 1」。
        var profile = CreateDefaultProfile();
        SeedLegacyValues(gameId, profile);
        list.Add(profile);
    }



    /// <summary>
    /// 把 0.19 上游按 GameId 存的单套配置读进第一个预设。
    /// <para>
    /// 旧键的读取都直接走 <see cref="AppConfig"/> 上按 GameId 的旧方法，不经过预设，所以不会递归；
    /// 这里只在预设列表为空时调用（见 <see cref="LoadInto"/>）。
    /// </para>
    /// </summary>
    private static void SeedLegacyValues(GameId gameId, GameLaunchProfile profile)
    {
        GameId legacyGameId = GetLegacyGameId(gameId);
        profile.Argument = AppConfig.GetStartArgument(legacyGameId);
        profile.EnableThirdPartyTool = AppConfig.GetEnableThirdPartyTool(legacyGameId);
        profile.ThirdPartyToolPath = AppConfig.GetThirdPartyToolPath(legacyGameId);
        // DX12 是三态：null = 跟随游戏本身默认值，false = 显式 DX11。
        profile.EnableDX12 = AppConfig.GetEnableDX12(legacyGameId);
        profile.CustomBg = AppConfig.GetCustomBg(legacyGameId);
        // main 的自定义背景开关是全局的（enable_custom_bg_{GameBiz}），0.19 把它收进了启动预设。
        profile.EnableCustomBg = AppConfig.GetValue<bool>(false, $"enable_custom_bg_{gameId.GameBiz.Value}", "");
        // 当前背景以前是全局键 Bg：迁移时把它读进这个预设，用户当前背景不丢。
        profile.Bg = AppConfig.GetBg(legacyGameId);
        // 自动登录以前是全局开关（main 默认开启，键 EnableAuthTicketLoginV2），游戏设置页里还能按游戏单独覆盖；
        // 迁移时按游戏取旧的按游戏值，没记过就沿用全局（总闸已由 AppConfig.MigrateLegacySettings 从旧键迁移过来）。
        profile.EnableAuthTicketLogin = GetLegacyEnableAuthTicketLogin(gameId.GameBiz) ?? AppConfig.AuthLoginGameByPassportAccount;
        // 显示游戏公告以前也是全局开关，迁移时直接取全局值。
        profile.EnableBannerAndPost = AppConfig.EnableBannerAndPost;
    }



    /// <summary>
    /// 迁移旧配置时用的游戏 ID。
    /// <para>
    /// 内置渠道取该区服的标准 GameId：崩坏三国际服一个区服对应多个 GameId（不同国家/地区），
    /// 旧配置只迁标准那个，其余地区 GameId 上的旧值不会迁移（0.19 的启动器 UI 也只展示标准那个区服）。
    /// 自己添加的渠道直接用这个游戏自己的 GameId，0.19 的旧配置本来就是按 GameId 存的。
    /// </para>
    /// </summary>
    /// <param name="gameId">游戏。</param>
    /// <returns>读旧配置时用的 GameId。</returns>
    private static GameId GetLegacyGameId(GameId gameId)
    {
        if (IsIndependentChannel(gameId))
        {
            return gameId;
        }
        return AppConfig.GetLegacyGameId(gameId.GameBiz) ?? gameId;
    }


    /// <summary>
    /// main 里按游戏保存的自动登录开关（<c>EnableAuthTicketLogin_{GameBiz}</c>，游戏设置页改过才有这一行）。
    /// </summary>
    /// <param name="gameBiz">游戏区服。</param>
    /// <returns>旧版本里这个游戏的值；没记过时返回 <see langword="null"/>。</returns>
    private static bool? GetLegacyEnableAuthTicketLogin(GameBiz gameBiz)
    {
        if (string.IsNullOrWhiteSpace(gameBiz.Value))
        {
            return null;
        }
        return AppConfig.GetValue<bool?>(null, $"EnableAuthTicketLogin_{gameBiz.Value}", "");
    }



    /// <summary>
    /// 迁移用的空预设，只定下内部名和默认名序号；配置值随后由 <see cref="SeedLegacyValues"/> 覆盖。
    /// </summary>
    private static GameLaunchProfile CreateDefaultProfile()
    {
        var profile = new GameLaunchProfile
        {
            Id = GameLaunchProfile.DefaultId,
            // 默认名序号：迁移过来的第一个预设固定是 1。
            Number = 1,
            Argument = null,
            // 自动登录默认开启（迁移时会用旧配置覆盖它）。
            EnableAuthTicketLogin = true,
            EnableDX12 = null,
            EnableThirdPartyTool = false,
            ThirdPartyToolPath = null,
            CustomBg = null,
            EnableCustomBg = false,
            Bg = null,
            // 显示游戏公告不预设值：没记过这一项时读取会回退到全局开关（默认为开）。
            EnableBannerAndPost = null,
        };
        profile.Index = 1;
        return profile;
    }



    /// <summary>
    /// 补齐内部名、补默认名序号、刷新当前位置。**不改任何预设的名字。**
    /// <list type="bullet">
    /// <item><see cref="GameLaunchProfile.Id"/>：缺失补一个，重复重新生成，保证唯一；</item>
    /// <item><see cref="GameLaunchProfile.Number"/>：只在缺失或重复时补一个当前没被占用的最小号
    /// （旧数据首次读取时正好补成 1..N，和以前的默认名一致），**已有的号一律不动**，
    /// 所以拖动排序、增删都不会给任何预设改名；</item>
    /// <item><see cref="GameLaunchProfile.Index"/>：刷成当前位置，只表示位置，不参与显示。</item>
    /// </list>
    /// </summary>
    private static void Normalize(List<GameLaunchProfile> profiles)
    {
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < profiles.Count; i++)
        {
            GameLaunchProfile profile = profiles[i];
            // 旧数据可能没有内部名，第一个预设补成固定名，其余补成新的 GUID。
            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                profile.Id = i == 0 ? GameLaunchProfile.DefaultId : Guid.NewGuid().ToString("N");
            }
            // 内部名重复时重新生成一个，保证 Id 唯一。
            while (!usedIds.Add(profile.Id))
            {
                profile.Id = Guid.NewGuid().ToString("N");
            }
            profile.Index = i + 1;
        }
        NormalizeNumbers(profiles);
    }



    /// <summary>
    /// 修正上一版迁移误播种的 DX12：那版把「没有记录」的三态读成了 <see langword="false"/>，
    /// 于是每个游戏的预设都变成「显式 DX11」。这里把「存储里根本没有这个游戏的 EnableDX12 行」
    /// 那种 false 还原成 null（跟随游戏默认），已经有记录的保持不动。
    /// <para>
    /// 只处理内置渠道：自己添加的渠道的预设是新造的，没有经历过那次误播种。
    /// </para>
    /// </summary>
    private static void ResetMisSeededDX12(GameId gameId, List<GameLaunchProfile> profiles)
    {
        if (IsIndependentChannel(gameId))
        {
            return;
        }
        try
        {
            GameId? legacyGameId = AppConfig.GetLegacyGameId(gameId.GameBiz);
            if (legacyGameId is null)
            {
                return;
            }
            if (AppConfig.GetValue<bool?>(null, "EnableDX12", legacyGameId.ToString()) is not null)
            {
                return;
            }
            foreach (GameLaunchProfile profile in profiles)
            {
                if (profile.EnableDX12 is false)
                {
                    profile.EnableDX12 = null;
                }
            }
        }
        catch { }
    }



    /// <summary>
    /// 默认名序号（<see cref="GameLaunchProfile.Number"/>）：缺失或重复的补一个当前没被占用的最小号，
    /// 已有的号保持原样。这是"名字属于预设本身、不随位置重新编号"的落点：
    /// 拖动排序只改列表顺序，不会走到这里改动任何已有序号。
    /// </summary>
    private static void NormalizeNumbers(List<GameLaunchProfile> profiles)
    {
        var used = new HashSet<int>();
        foreach (GameLaunchProfile profile in profiles)
        {
            // 缺号、或者和别人重号：先清成 0，下一轮统一补一个空闲号。
            if (profile.Number <= 0 || !used.Add(profile.Number))
            {
                profile.Number = 0;
            }
        }
        int next = 1;
        foreach (GameLaunchProfile profile in profiles)
        {
            if (profile.Number <= 0)
            {
                while (used.Contains(next))
                {
                    next++;
                }
                profile.Number = next;
                used.Add(next);
            }
        }
    }



    private static void Save(GameId gameId, List<GameLaunchProfile> profiles)
    {
        try
        {
            string json = JsonSerializer.Serialize(profiles, _jsonOptions);
            AppConfig.SetValue(json, ProfilesKey(gameId));
        }
        catch
        {
            // 设置写不进去时不影响运行，下次修改会再试一次。
        }
    }


    #endregion


}
