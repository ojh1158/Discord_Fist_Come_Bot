using System.Collections.Concurrent;
using Discord;

namespace DiscordBot.scripts.src.util;

/// <summary>
/// 파티 이름·닉네임 같은 사용자 입력이 공개 메시지에 들어갈 때
/// @everyone/@here/역할 멘션으로 핑이 나가지 않게 막는 헬퍼.
/// 의도된 멘션은 유저 ID를 명시해서만 허용한다.
/// </summary>
public static class MentionGuard
{
    public static AllowedMentions None => AllowedMentions.None;

    public static AllowedMentions ForUser(ulong userId) => ForUsers([userId]);

    public static AllowedMentions ForUsers(IEnumerable<ulong> userIds) => new()
    {
        // Discord 제한: allowed_mentions 유저 목록은 최대 100개
        UserIds = userIds.Distinct().Take(100).ToList(),
        MentionRepliedUser = false
    };
}

/// <summary>단순 인메모리 쿨다운 (스팸 방지용, 프로세스 재시작 시 초기화됨)</summary>
public static class CooldownGuard
{
    private static readonly ConcurrentDictionary<string, DateTime> LastUsed = new();
    private static readonly object Gate = new();

    public static bool TryAcquire(string key, TimeSpan cooldown, out TimeSpan remaining)
    {
        var now = DateTime.UtcNow;
        lock (Gate)
        {
            if (LastUsed.TryGetValue(key, out var last) && now - last < cooldown)
            {
                remaining = cooldown - (now - last);
                return false;
            }

            LastUsed[key] = now;
            remaining = TimeSpan.Zero;

            // 오래된 항목이 무한히 쌓이지 않게 가끔 정리한다
            if (LastUsed.Count > 10000)
            {
                foreach (var kv in LastUsed)
                {
                    if (now - kv.Value > TimeSpan.FromHours(1))
                        LastUsed.TryRemove(kv.Key, out _);
                }
            }
            return true;
        }
    }
}
