using Dapper;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;

namespace Starward.Features.Database;

/// <summary>
/// 自动签到开关从「按游戏」迁移到「按账号 + 游戏」（可重复执行）。
/// <para>
/// 旧版本一个游戏只有一个开关，批量签到会把这个游戏里所有账号的角色一起签掉。现在和米游社工具箱一样
/// 每个通行证账号各自开关：迁移时把旧开关的值展开到库里已经有角色的每个账号上，保持升级前后行为不变；
/// 之后各账号互不影响。旧键删掉，避免再出现第二份「总开关」。
/// </para>
/// </summary>
internal static class AutoSignInSettingMigration
{

    /// <summary>迁移完成标记，避免每次启动都扫一遍。</summary>
    private const string DoneKey = "AutoSignInPerAccountMigrated";


    /// <summary>自动签到开关的键前缀。</summary>
    private const string KeyPrefix = "auto_sign_in_enabled_";


    /// <summary>从工具箱 Cookie 里取通行证账号 ID。</summary>
    private static readonly Regex CookieAccountIdRegex = new(@"account_id=(\d+)", RegexOptions.Compiled);



    /// <summary>
    /// 执行迁移。可以在已有数据的库上重复执行：旧键已经迁移过时直接返回。
    /// </summary>
    public static void Migrate(SqliteConnection con)
    {
        try
        {
            if (con.QueryFirstOrDefault<long>("""
                SELECT COUNT(1) FROM Setting WHERE Key = @key AND GameId = '';
                """, new { key = DoneKey }) > 0)
            {
                return;
            }
            List<SettingRow> settings = con.Query<SettingRow>("""
                SELECT Key, Value FROM Setting WHERE GameId = '' AND Key GLOB @pattern;
                """, new { pattern = KeyPrefix + "*" }).AsList();
            List<RoleRow> roles = settings.Count > 0
                ? con.Query<RoleRow>("""
                    SELECT GameBiz, Aid, Cookie FROM GameRecordRole
                    WHERE Cookie IS NOT NULL AND Cookie <> '';
                    """).AsList()
                : [];
            foreach (SettingRow setting in settings)
            {
                string suffix = setting.Key[KeyPrefix.Length..];
                if (string.IsNullOrWhiteSpace(suffix))
                {
                    continue;
                }
                int separator = suffix.LastIndexOf('_');
                string lastSegment = separator >= 0 ? suffix[(separator + 1)..] : suffix;
                if (lastSegment.Length > 0 && lastSegment.All(char.IsAsciiDigit))
                {
                    // 已经是「游戏 + 账号」的新键（键尾是账号 ID），不要再动。
                    continue;
                }
                if (IsTrue(setting.Value))
                {
                    foreach (RoleRow role in roles)
                    {
                        if (!string.Equals(NormalizeGameBiz(role.GameBiz), suffix, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        long accountId = role.Aid > 0 ? role.Aid : ParseCookieAccountId(role.Cookie);
                        if (accountId <= 0)
                        {
                            continue;
                        }
                        con.Execute("""
                            INSERT OR REPLACE INTO Setting (Key, GameId, Value) VALUES (@key, '', 'True');
                            """, new { key = $"{KeyPrefix}{suffix}_{accountId}" });
                    }
                }
                con.Execute("DELETE FROM Setting WHERE GameId = '' AND Key = @key;", new { key = setting.Key });
            }
            con.Execute("""
                INSERT OR REPLACE INTO Setting (Key, GameId, Value) VALUES (@key, '', '1');
                """, new { key = DoneKey });
            Debug.WriteLine("Migrated the auto sign-in switches to per passport account.");
        }
        catch (Exception ex)
        {
            // 迁移失败不能拦住启动；下次启动会重试（只做幂等写入 / 删除）。
            Debug.WriteLine($"Migrate the auto sign-in switches failed: {ex}");
        }
    }



    /// <summary>
    /// 自动签到设置里 bilibili 和国服共用一份，判断角色属于哪个设置键时先归一化。
    /// </summary>
    private static string NormalizeGameBiz(string? gameBiz)
    {
        if (string.IsNullOrWhiteSpace(gameBiz))
        {
            return "";
        }
        return gameBiz.EndsWith("_bilibili", StringComparison.Ordinal) ? gameBiz[..^"_bilibili".Length] + "_cn" : gameBiz;
    }



    private static long ParseCookieAccountId(string? cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return 0;
        }
        Match match = CookieAccountIdRegex.Match(cookie);
        return match.Success && long.TryParse(match.Groups[1].Value, out long accountId) ? accountId : 0;
    }



    private static bool IsTrue(string? value)
    {
        return bool.TryParse(value, out bool result) && result
               || string.Equals(value?.Trim(), "1", StringComparison.OrdinalIgnoreCase);
    }



    private sealed class SettingRow
    {
        public string Key { get; set; } = "";
        public string? Value { get; set; }
    }



    private sealed class RoleRow
    {
        public string? GameBiz { get; set; }
        public long Aid { get; set; }
        public string? Cookie { get; set; }
    }


}
