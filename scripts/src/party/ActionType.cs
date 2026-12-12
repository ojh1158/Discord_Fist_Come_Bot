namespace DiscordBot.scripts.src.party;

public enum ActionType
{
    _,
    Error,
    PartyNull,
    Exists,
    Wait,
    Join,
    Leave,
    NoExists,
    Closed,
    WaitFull,
    Expired,
}

public static class ActionTypeExtensions
{
    private static Dictionary<ActionType, string> dic = new()
    {
        { ActionType.Error , "알 수 없는 오류가 나타났습니다."},
        { ActionType.PartyNull , "파티를 찾을 수 없었습니다."},
        { ActionType.Exists , "파티에 이미 참가하고있습니다."},
        { ActionType.Wait , "파티 대기열에 추가되었습니다."},
        { ActionType.Join , "파티에 참가하였습니다."},
        { ActionType.Leave , "파티에서 탈퇴하였습니다."},
        { ActionType.NoExists , "파티에서 이미 나갔습니다."},
        { ActionType.Closed , "마감된 파티에는 참가할 수 없습니다."},
        { ActionType.WaitFull , "대기열이 가득 찼습니다."},
        { ActionType.Expired , "만료된 파티입니다."}
    };

    public static string Comment(this ActionType actionType)
    {
        return dic[actionType];
    }
}