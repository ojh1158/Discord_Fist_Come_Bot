using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Discord;
using Discord.WebSocket;
using DiscordBot.scripts.db.Services;
using DiscordBot.scripts.src.util;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Emoji = DiscordBot.scripts.src.util.Emoji;

namespace DiscordBot.scripts.src.Services;

public class PartyRenderScheduler(IServiceProvider services) : ISingleton
{
    private const int DebounceMs = 600;
    private const int VerifyMs = 2500;

    private readonly ConcurrentDictionary<string, long> _seq = new();
    private readonly ConcurrentDictionary<string, (bool IsAllMessage, string Message, AllowedMentions? AllowedMentions)> _latestArgs = new();
    // 마지막으로 실제 수정한 렌더 내용의 지문. 검증 렌더가 동일하면 메시지 수정을 생략한다.
    private readonly ConcurrentDictionary<string, string> _lastFingerprint = new();

    public async Task<bool> RequestAsync(string partyKey, bool isAllMessage = false, string message = "", bool immediate = false, AllowedMentions? allowedMentions = null)
    {
        if (string.IsNullOrEmpty(partyKey)) return false;

        var mySeq = _seq.AddOrUpdate(partyKey, 1, (_, v) => v + 1);
        _latestArgs[partyKey] = (isAllMessage, message, allowedMentions);

        if (!immediate)
        {
            try
            {
                await Task.Delay(DebounceMs);
            }
            catch (TaskCanceledException)
            {
                return false;
            }
        }

        if (_seq.TryGetValue(partyKey, out var latest) && latest != mySeq)
        {
            Log.Debug("[Render] coalesced party={partyKey} seq={seq} (latest={latest})", partyKey, mySeq, latest);
            return false;
        }

        using (await PartyLocks.AcquireAsync(RenderLockKey(partyKey)))
        {
            if (_seq.TryGetValue(partyKey, out var latestUnderLock) && latestUnderLock != mySeq)
            {
                Log.Debug("[Render] coalesced-under-lock party={partyKey} seq={seq}", partyKey, mySeq);
                return false;
            }

            (bool IsAllMessage, string Message, AllowedMentions? AllowedMentions) args = (isAllMessage, message, allowedMentions);
            if (_latestArgs.TryGetValue(partyKey, out var latestArgs)) args = latestArgs;

            var writePending = HasPendingWrites(partyKey);
            await RenderFreshAsync(partyKey, args.IsAllMessage, args.Message, hasPending: writePending, allowedMentions: args.AllowedMentions);

            // 렌더 시점에 배치 동료들의 쓰기가 아직 끝나지 않았을 수 있으므로,
            // 대기 여부와 무관하게 항상 검증 렌더를 예약해 최종 상태를 한 번 더 그린다.
            // 내용이 같으면 지문 비교로 메시지 수정을 생략한다.
            ScheduleVerify(partyKey, mySeq);

            return true;
        }
    }

    private static string RenderLockKey(string partyKey) => $"render_{partyKey}";

    private bool HasPendingWrites(string partyKey)
    {
        try
        {
            var delayQueue = services.GetService<TaskDelayQueue>();
            var state = delayQueue?.GetQueueState(partyKey);
            return state != null && state.WaitingCount > 0;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[Render] 대기 확인 실패 party={partyKey}", partyKey);
            return false;
        }
    }

    private void ScheduleVerify(string partyKey, long mySeq)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(VerifyMs);

                if (_seq.TryGetValue(partyKey, out var latest) && latest != mySeq)
                    return;

                using (await PartyLocks.AcquireAsync(RenderLockKey(partyKey)))
                {
                    if (_seq.TryGetValue(partyKey, out var latestUnderLock) && latestUnderLock != mySeq)
                        return;

                    var writePending = HasPendingWrites(partyKey);
                    await RenderFreshAsync(partyKey, isAllMessage: false, message: "", hasPending: writePending, allowedMentions: null);

                    // 검증 시점에도 쓰기가 남아 있으면 한 번 더 예약한다.
                    // 단, 그 쓰기들의 렌더 요청이 seq를 올리면 이 예약은 자연히 취소된다.
                    if (writePending)
                        ScheduleVerify(partyKey, mySeq);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[Render] 검증 렌더 실패 party={partyKey}", partyKey);
            }
        });
    }

    private async Task RenderFreshAsync(string partyKey, bool isAllMessage, string message, bool hasPending = false, AllowedMentions? allowedMentions = null)
    {
        var partyService = services.GetRequiredService<PartyService>();
        var discord = services.GetRequiredService<DiscordServices>();
        var client = services.GetRequiredService<DiscordSocketClient>();

        var party = await partyService.GetPartyEntityAsync(partyKey);
        if (party == null)
        {
            Log.Debug("[Render] party not found party={partyKey}", partyKey);
            return;
        }

        var partyEmbeds = await discord.UpdatedEmbeds(party);
        var component = discord.UpdatedComponent(party);

        Embed[] embeds;
        if (hasPending)
        {
            var waitingBuilder = new EmbedBuilder();
            waitingBuilder.WithColor(Color.Red);
            waitingBuilder.WithDescription($"작업이 남아있습니다... 처리 중입니다 {Emoji.Processing}");
            // 임베드 최대 10개 제한: 파티 임베드가 이미 10개면 대기 임베드를 붙이지 않는다.
            embeds = partyEmbeds.Length < PartyEmbedBuilder.MaxEmbedCount
                ? [.. partyEmbeds, waitingBuilder.Build()]
                : partyEmbeds;
        }
        else
        {
            embeds = partyEmbeds;
        }

        var options = new RequestOptions
        {
            Timeout = 60000,
            RetryMode = RetryMode.AlwaysRetry
        };

        var channel = await client.GetChannelAsync(party.CHANNEL_KEY) as ISocketMessageChannel;
        if (channel == null)
        {
            Log.Warning("[Render] channel not found party={partyKey} channel={channel}", partyKey, party.CHANNEL_KEY);
            return;
        }

        var cacheKey = party.MESSAGE_KEY + "_MessageKey";
        if (!CacheManager.Cache.TryGetValue(cacheKey, out IUserMessage? originalMessage) || originalMessage == null)
        {
            try
            {
                originalMessage = await channel.GetMessageAsync(party.MESSAGE_KEY, options: options) as IUserMessage;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Render] 원본 메시지 조회 실패 party={partyKey}", partyKey);
                return;
            }

            if (originalMessage != null)
                CacheManager.Cache.Set(cacheKey, originalMessage, CacheManager.GetOptions());
        }

        if (originalMessage != null)
        {
            try
            {
                var fingerprint = ComputeFingerprint(party.CHANNEL_KEY, party.MESSAGE_KEY, embeds, component);
                var unchanged = _lastFingerprint.TryGetValue(partyKey, out var lastFingerprint)
                    && lastFingerprint == fingerprint;

                if (!unchanged)
                {
                    await originalMessage.ModifyAsync(msg =>
                    {
                        msg.Content = null;
                        msg.Embeds = embeds;
                        msg.Components = component;
                    }, options);
                    _lastFingerprint[partyKey] = fingerprint;
                }
                else
                {
                    Log.Debug("[Render] unchanged, skip modify party={partyKey}", partyKey);
                }

                if (isAllMessage)
                {
                    // 파티 이름/닉네임에 든 @everyone·역할 멘션이 핑으로 나가지 않게 기본 차단하고,
                    // 파티원 호출처럼 의도된 경우에만 호출 측이 유저 ID를 명시해 넘긴다.
                    await originalMessage.ReplyAsync(message, allowedMentions: allowedMentions ?? MentionGuard.None, options: options);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Render] 메시지 수정 실패 party={partyKey}", partyKey);
            }
        }
        else
        {
            try
            {
                await channel.SendMessageAsync($"{party.DISPLAY_NAME} 파티에 대한 원본 메세지를 찾을 수 없습니다. 파티를 해산합니다.", allowedMentions: MentionGuard.None, options: options);
                await partyService.ExpirePartyAsync(party.MESSAGE_KEY);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Render] 해산 메시지 실패 party={partyKey}", partyKey);
            }
        }
    }

    private static string ComputeFingerprint(ulong channelKey, ulong messageKey, Embed[] embeds, MessageComponent component)
    {
        var sb = new StringBuilder();
        sb.Append(channelKey).Append('/').Append(messageKey);
        foreach (var embed in embeds)
        {
            // 타임스탬프는 렌더마다 달라지므로 지문에서 제외한다.
            sb.Append('\n').Append(embed.Title)
              .Append('\n').Append(embed.Description)
              .Append('\n').Append(embed.Author?.Name)
              .Append('\n').Append(embed.Footer?.Text)
              .Append('\n').Append(embed.Color?.RawValue);
        }
        AppendComponent(sb, component.Components);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static void AppendComponent(StringBuilder sb, IReadOnlyCollection<IMessageComponent> components)
    {
        foreach (var component in components)
        {
            switch (component)
            {
                case ActionRowComponent row:
                    AppendComponent(sb, row.Components);
                    break;
                case ButtonComponent button:
                    sb.Append('\n').Append(button.CustomId)
                      .Append('|').Append(button.Label)
                      .Append('|').Append(button.Style)
                      .Append('|').Append(button.IsDisabled);
                    break;
                default:
                    sb.Append('\n').Append(component.Type);
                    break;
            }
        }
    }
}
