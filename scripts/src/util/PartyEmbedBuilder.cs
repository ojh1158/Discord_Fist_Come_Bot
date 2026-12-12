using System.Text;
using Discord;
using DiscordBot.scripts.db.Models;
using DiscordBot.scripts.src.party;

namespace DiscordBot.scripts.src.util;

/// <summary>
/// 파티 임베드를 만든다. 참가자/대기열이 길면 설명을 여러 임베드로 나눠
/// 전원이 표시되게 한다. Discord 제한: 임베드당 설명 4096자,
/// 메시지 전체 임베드 텍스트 합계 6000자, 임베드 최대 10개.
/// 풀 포맷(멘션+닉네임)으로 합계가 넘칠 것으로 예상되면
/// 간결 포맷(멘션 위주)으로 자동 전환한다.
/// </summary>
public static class PartyEmbedBuilder
{
    // 설명 4096자 제한에 여유를 둔 임베드당 상한
    public const int MaxDescriptionLength = 3900;
    // 메시지 전체 임베드 텍스트 합계 제한. 설명 예산은 제목/작성자/푸터 몫을 빼고 계산한다.
    public const int TotalEmbedTextLimit = 6000;
    public const int MaxEmbedCount = 10;

    public static Embed[] BuildEmbeds(PartyEntity party, string? ownerAvatarUrl)
    {
        var descriptions = BuildDescriptions(party);
        var color = GetColor(party);
        var state = party.IS_EXPIRED ? " (만료)" : party.IS_CLOSED ? " (일시정지)" : "";
        var title = $"**{party.DISPLAY_NAME}** {state}";

        var embeds = new Embed[descriptions.Count];
        for (var i = 0; i < descriptions.Count; i++)
        {
            var builder = new EmbedBuilder()
                .WithDescription(descriptions[i])
                .WithColor(color);

            if (i == 0)
            {
                builder
                    .WithTitle(title)
                    .WithAuthor(party.OWNER_NICKNAME ?? "알 수 없음", ownerAvatarUrl)
                    .WithFooter($"버그제보(Discord): ojh1158 Version: {Constant.VERSION}")
                    .WithCurrentTimestamp();
            }
            else
            {
                builder.WithTitle($"**{party.DISPLAY_NAME}** {state} (계속 {i + 1}/{descriptions.Count})");
            }

            embeds[i] = builder.Build();
        }

        return embeds;
    }

    /// <summary>
    /// 임베드 설명들을 만든다. 각 설명은 MaxDescriptionLength 이하,
    /// 합계는 설명 예산 이하를 목표로 하며, 멤버 전원이 포함된다.
    /// </summary>
    public static IReadOnlyList<string> BuildDescriptions(PartyEntity party)
    {
        // 풀 포맷을 먼저 시도하고, 예산을 넘으면 간결 포맷으로 전환한다.
        var budget = DescriptionBudget(party);
        var full = BuildLines(party, compact: false);
        if (TotalLength(full) <= budget)
            return Chunk(full);

        var compact = BuildLines(party, compact: true);
        return Chunk(compact);
    }

    private static int DescriptionBudget(PartyEntity party)
    {
        // 제목(첫 임베드+후속 임베드들)/작성자/푸터/대기 중 임베드 몫을 예약한다.
        var overhead = party.DISPLAY_NAME.Length * 3
            + (party.OWNER_NICKNAME?.Length ?? 0)
            + 200;
        return Math.Max(1000, TotalEmbedTextLimit - overhead);
    }

    private static Color GetColor(PartyEntity party)
    {
        var memberCount = Math.Min(party.Members.Count, party.MAX_COUNT_MEMBER);
        var color = Color.Blue;
        if (party.MAX_COUNT_MEMBER == memberCount) color = Color.Green;
        if (party.IS_CLOSED) color = Color.Orange;
        if (party.IS_EXPIRED) color = Color.Red;
        return color;
    }

    private static List<string> BuildLines(PartyEntity party, bool compact)
    {
        var members = party.Members.Count <= party.MAX_COUNT_MEMBER
            ? party.Members
            : party.Members[..party.MAX_COUNT_MEMBER];
        var waiters = party.Members.Count > party.MAX_COUNT_MEMBER
            ? party.Members[party.MAX_COUNT_MEMBER..]
            : new List<PartyMemberEntity>();

        var lines = new List<string>();

        if (party.START_DATE.HasValue)
            lines.Add($"**시작시간: {party.START_DATE.Value.ToDiscordRelativeTimestamp()} ({party.START_DATE.Value.ToKoreanDisplayString()}) **");
        if (party.VOICE_CHANNEL_KEY != null)
            lines.Add($"**파티장소: <#{party.VOICE_CHANNEL_KEY}> **");
        if (party.EXPIRE_DATE.HasValue)
            lines.Add($"**만료시간: {party.EXPIRE_DATE.Value.ToDiscordRelativeTimestamp()} ({party.EXPIRE_DATE.Value.ToKoreanDisplayString()})**");
        if (lines.Count == 0)
            lines.Add("");

        lines.Add("");
        lines.Add($"** 참가자: {members.Count}/{party.MAX_COUNT_MEMBER} **");
        lines.Add("");

        if (members.Count == 0)
        {
            lines.Add("없음");
        }
        else if (!compact)
        {
            foreach (var member in members)
                lines.Add($"**<@{member.USER_ID}> ({member.USER_NICKNAME})**");
        }
        else
        {
            // 간결 포맷: 멘션만 한 줄에 여러 명씩 packed 해 합계 제한 안에 전원을 넣는다.
            lines.AddRange(PackMentions(members.Select(m => $"<@{m.USER_ID}>")));
        }

        if (waiters.Count > 0)
        {
            lines.Add("====================");
            lines.Add($"**대기열: {waiters.Count}**");
            if (!compact)
            {
                for (var i = 0; i < waiters.Count; i++)
                    lines.Add($"순번: {i + 1} | 닉네임: <@{waiters[i].USER_ID}> ({waiters[i].USER_NICKNAME})");
            }
            else
            {
                lines.AddRange(PackMentions(waiters.Select((m, i) => $"{i + 1}.<@{m.USER_ID}>")));
            }
        }

        return lines;
    }

    private static IEnumerable<string> PackMentions(IEnumerable<string> mentions)
    {
        var sb = new StringBuilder();
        foreach (var mention in mentions)
        {
            if (sb.Length > 0 && sb.Length + 1 + mention.Length > 200)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(mention);
        }
        if (sb.Length > 0)
            yield return sb.ToString();
    }

    private static int TotalLength(List<string> lines)
    {
        var total = 0;
        foreach (var line in lines)
            total += line.Length + 1; // 줄바꿈 포함
        return total;
    }

    private static IReadOnlyList<string> Chunk(List<string> lines)
    {
        var chunks = new List<string>();
        var sb = new StringBuilder();

        foreach (var line in lines)
        {
            // 한 줄 자체가 상한을 넘는 경우(긴 닉네임 등)는 그 줄만 잘라 넣는다.
            var safeLine = line.Length > MaxDescriptionLength ? line[..MaxDescriptionLength] : line;

            if (sb.Length > 0 && sb.Length + 1 + safeLine.Length > MaxDescriptionLength)
            {
                chunks.Add(sb.ToString());
                sb.Clear();
            }

            if (sb.Length > 0) sb.Append('\n');
            sb.Append(safeLine);
        }

        if (sb.Length > 0 || chunks.Count == 0)
            chunks.Add(sb.ToString());

        // 임베드 개수 상한을 넘으면 마지막 임베드에 합친다.
        // 정원+대기 상한(200명) 안에서는 간결 포맷으로 도달하지 않는 안전장치다.
        while (chunks.Count > MaxEmbedCount)
        {
            var last = chunks[^1];
            chunks.RemoveAt(chunks.Count - 1);
            chunks[^1] = chunks[^1] + "\n" + last;
        }

        return chunks;
    }
}
