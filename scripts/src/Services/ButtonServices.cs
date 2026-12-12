using System.Globalization;
using System.Text;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using DiscordBot.scripts.db.Models;
using DiscordBot.scripts.db.Services;
using DiscordBot.scripts.src.party;
using DiscordBot.scripts.src.Tools;
using DiscordBot.scripts.src.util;
using Serilog;
using ActionType = DiscordBot.scripts.src.party.ActionType;

namespace DiscordBot.scripts.src.Services;

public class ButtonServices : BaseServices
{
    private readonly UserService userService;
    private readonly PartyService partyService;
    private readonly GuildService guildService;
    private readonly PartyQueueServices partyQueueServices;
    private readonly TeamTool teamTool;
    private readonly SlashCommandServices slashCommandServices;

    public ButtonServices(DiscordServices services, UserService userService, PartyQueueServices partyQueueServices, PartyService partyService, GuildService guildService, TeamTool teamTool, SlashCommandServices slashCommandServices) : base(services)
    {
        Services.client.ButtonExecuted += HandleButtonAsync;
        this.userService = userService;
        this.partyService = partyService;
        this.guildService = guildService;
        this.partyQueueServices = partyQueueServices;
        this.teamTool = teamTool;
        this.slashCommandServices = slashCommandServices;
    }
    
    private async Task HandleButtonAsync(SocketMessageComponent component)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ProcessButtonAction(component);
            }
            catch (Exception e)
            {
                Log.Error($"{e.Message}\n{e.StackTrace}");
            }
        });

        await Task.CompletedTask;
    }

    private async Task ProcessButtonAction(SocketMessageComponent component)
    {
        var customId = component.Data.CustomId;
        
        // CustomId 파싱: "{action}_{messageId}" 또는 "{action}_{messageId}_{extra}"
        // 하위 호환성: "party_{action}_{messageId}" 형식도 지원
        var parts = customId.Split('_');
        if (parts.Length < 2)
            return;
        
        if (parts[0] == Constant.USER_ALERT_SETTING_KEY)
        {
            await UserSetting(component, parts);
            return;
        }
        
        string action;
        int messageIdIndex;
        
        // 이전 형식 지원: "party_{action}_{messageId}"
        if (parts[0] == "party" && parts.Length >= 3)
        {
            action = parts[1];
            messageIdIndex = 2;
        }
        // 새로운 형식: "{action}_{messageId}"
        else
        {
            action = parts[0];
            messageIdIndex = 1;
        }

        if (messageIdIndex >= parts.Length)
            return;
        
        var partyKey = parts[messageIdIndex];

        // 만료된 파티의 팀 버튼: 다시 만들기는 차단, 삭제는 메시지만 정리한다.
        // 팀 결과 메시지를 "작업 중..."으로 덮어쓰지 않도록 ack(InitCommands) 전에 처리한다.
        // GetPartyEntityAsync는 만료 파티를 null로 돌려주므로 null도 만료로 취급한다.
        if (action is Constant.TEAM_AGAIN_KEY or Constant.TEAM_REMOVE_KEY)
        {
            var preview = await partyService.GetPartyEntityAsync(partyKey);
            if (preview is null || preview.IS_EXPIRED)
            {
                if (action == Constant.TEAM_AGAIN_KEY)
                {
                    await Services.RespondMessageWithExpire(component, time: 10, message: "만료된 파티에서는 팀을 다시 만들 수 없습니다.");
                }
                else
                {
                    // 만료 파티는 조회가 null이라 파티 권한을 확인할 수 없다.
                    // 팀을 만든 사람(버튼 customId에 기록) 또는 관리자만 삭제할 수 있게 한다.
                    var creatorId = parts.Length > 2 && ulong.TryParse(parts[2], out var parsedCreator) ? parsedCreator : 0;
                    var isAdmin = component.User is SocketGuildUser guildUser && guildUser.GuildPermissions.Administrator;
                    if (component.User.Id != creatorId && !isAdmin && component.User.Id != Constant.MAKE_USER_ID)
                    {
                        await Services.RespondMessageWithExpire(component, time: 10, message: "권한이 없어 팀 메시지를 삭제할 수 없습니다.");
                        return;
                    }
                    try
                    {
                        await component.Message.DeleteAsync();
                        await Services.RespondMessageWithExpire(component, time: 10, message: "팀 메시지를 삭제했습니다.");
                    }
                    catch
                    {
                        await Services.RespondMessageWithExpire(component, time: 10, message: "팀 메시지 삭제에 실패했습니다.");
                    }
                }
                return;
            }
        }

        await InitCommands(component, action);

        // 생성 모달 시간 실패 후 3지선다: pendingId 기준이라 파티 조회 전에 처리한다
        if (action is Constant.CREATE_OPEN_KEY or Constant.CREATE_RETRY_KEY or Constant.CREATE_CANCEL_KEY)
        {
            await ProcessCreateFailActionAsync(component, action, partyKey);
            return;
        }

        var isAllMessage = false;
        AllowedMentions? allMessageMentions = null;
        var message = "알 수 없는 오류가 나타났습니다.";
        var isAddSettingButton = false;

        var partyEntity = await partyService.GetPartyEntityAsync(partyKey);
        var partyClass = new PartyClass();
        var error = await partyClass.Init(partyEntity, component, Services.client);
        var party = partyClass.Entity;
        
        if (error is not "")
        {
            await component.ModifyOriginalResponseAsync(m => m.Content = error);
            return;
        }

        ActionType type;

        switch (action)
        {
            case Constant.JOIN_KEY:
                var result = await partyQueueServices.Queue(party.PARTY_KEY, partyClass.UserId, partyClass.UserNickname, ActionType.Join, component);
                if (result?.AfterEntity is null || result.ResultType is not ActionType.Join) return;
                Services.SendUserAlert(result.AfterEntity, component.User, action);
                return;
                
            case Constant.LEAVE_KEY:
                result = await partyQueueServices.Queue(party.PARTY_KEY, partyClass.UserId, partyClass.UserNickname, ActionType.Leave, component);
                try
                {
                    if (result?.AfterEntity is null || result.ResultType is not ActionType.Leave) return;
                        
                    Services.SendUserAlert(result.AfterEntity, component.User, action);

                    if (party.Members.Count > party.MAX_COUNT_MEMBER)
                    {
                        var userEntity = party.Members[party.MAX_COUNT_MEMBER];
                            
                        if (result.AfterEntity.MemberOnly.Find(d => d.USER_ID == userEntity.USER_ID) != null)
                        {
                            var user = await Services.client.Rest.GetUserAsync(userEntity.USER_ID);
                                
                            Services.SendUserAlert(result.AfterEntity, user, Constant.USER_ALERT_JOIN_PARTY_TO_WAIT_FLAG);
                        }
                    }
                }
                catch (Exception exception)
                {
                    Log.Error(exception, exception.Message);
                }
                return;
            case Constant.OPTION_KEY:
                // 옵션 버튼들 만들기
                var componentBuilder = new ComponentBuilder();
                
                componentBuilder.WithButton("개인 알림 설정",$"{Constant.USER_ALERT_SETTING_KEY}_{Constant.USER_ALERT_SETTING_OPEN_KEY}", ButtonStyle.Success, row:0);

                if (partyClass is {IsAdmin: true} or {IsPartyMember: true} or {IsOwner: true} or {IsWater:true})
                {
                    // componentBuilder.WithButton(Constant.PULLING_UP_KEY,$"{Constant.PULLING_UP_KEY}_{partyKey}", ButtonStyle.Success, row:1);
                    componentBuilder.WithButton(Constant.TEAM_KEY,$"{Constant.TEAM_KEY}_{partyKey}", ButtonStyle.Success, row:1);
                }

                if (partyClass is {IsAdmin: true} or {IsPartyMember: true} or {IsOwner: true} && party.Members.Count >= 1)
                {
                    componentBuilder.WithButton(Constant.PING_KEY, $"{Constant.PING_KEY}_{partyKey}", ButtonStyle.Success, row:1);
                    if (partyClass.IsAdmin || partyClass.IsOwner)
                    {
                        componentBuilder.WithButton(Constant.KICK_KEY,$"{Constant.KICK_KEY}_{partyKey}", ButtonStyle.Primary, row:2);
                    }
                }

                if (partyClass.IsAdmin || partyClass.IsOwner)
                {
                    componentBuilder.WithButton(Constant.JOIN_AUTO_KEY, $"{Constant.JOIN_AUTO_KEY}_{partyKey}", ButtonStyle.Primary, row:2);
                    componentBuilder.WithButton(Constant.PARTY_KEY,$"{Constant.PARTY_KEY}_{partyKey}", ButtonStyle.Primary, row:2);
                    componentBuilder.WithButton(Constant.TIME_SETTING_KEY,$"{Constant.TIME_SETTING_KEY}_{partyKey}", ButtonStyle.Primary, row:2);
                    
                    componentBuilder.WithButton(Constant.MOVE_OWNER_KEY, $"{Constant.MOVE_OWNER_KEY}_{partyKey}", ButtonStyle.Primary, row:3);
                    componentBuilder.WithButton(party.IS_CLOSED ? "재개" : Constant.CLOSE_KEY, $"{Constant.CLOSE_KEY}_{partyKey}", party.IS_CLOSED ? ButtonStyle.Success : ButtonStyle.Danger, row:3);
                    componentBuilder.WithButton(Constant.EXPIRE_KEY, $"{Constant.EXPIRE_KEY}_{partyKey}", ButtonStyle.Secondary, row:3);
                }
                
                await component.ModifyOriginalResponseAsync( m =>
                {
                    m.Content = "버튼을 선택해주세요.";
                    m.Components = componentBuilder.Build();
                });

                await Services.RespondMessageWithExpire(component, time: 30);
                return;
            case Constant.CLOSE_KEY:
                
                var closed = party.IS_CLOSED;
                var e = party.IS_CLOSED ? "오픈" : "마감";
                
                if (partyClass is { IsOwner: false, IsAdmin: false })
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = $"❌ 파티를 생성한 사람만 {e}할 수 있습니다.";
                    });
                    await Services.RespondMessageWithExpire(component);
                    return;
                }
                
                if (!await partyService.SetPartyCloseAsync(partyKey, !closed))
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = "❌ 파티 조작에 실패하였습니다.";
                    });
                    await Services.RespondMessageWithExpire(component);
                    return;   
                }

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = $"✅ 파티를 {e}했습니다.";
                });
                await Services.RespondMessageWithExpire(component);
                
                party.IS_CLOSED = !closed;
                message = $"{partyClass.UserRoleString}님이 {party.DISPLAY_NAME} 파티를 {e}하였습니다.";
                isAllMessage = true;
                break;
            case Constant.PING_KEY:
    
                if (partyClass is { IsOwner: false, IsAdmin: false, IsPartyMember: false })
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = "❌ 관리자, 파티원, 파티장만 호출할 수 있습니다!";
                    });
                    await Services.RespondMessageWithExpire(component);
                    return;
                }
    
                if (!CooldownGuard.TryAcquire($"ping:{partyKey}", TimeSpan.FromSeconds(30), out var pingRemaining))
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = $"❌ 호출은 {Math.Ceiling(pingRemaining.TotalSeconds)}초 후에 다시 할 수 있습니다.";
                    });
                    await Services.RespondMessageWithExpire(component);
                    return;
                }

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = "✅ 파티원을 호출했습니다.";
                });
                await Services.RespondMessageWithExpire(component);
    
                // 1. 안전하게 현재 파티원 전원의 멘션 문자열 배열을 만듭니다.
                var allMentions = party.Members[..Math.Min(party.Members.Count, party.MAX_COUNT_MEMBER)].Select(m => $"<@{m.USER_ID}>");
    
                // 2. 💡 .Chunk(50)을 사용하여 50명씩 덩어리로 쪼갭니다.
                var chunks = allMentions.Chunk(50);
    
                // 3. StringBuilder를 사용해 50명 단위로 줄바꿈을 하며 합쳐줍니다.
                var sb = new StringBuilder();
                sb.AppendLine($"🔔 {partyClass.UserRoleString}님이 파티원을 호출하였습니다!");
    
                foreach (var chunk in chunks)
                {
                    // 50명의 멘션을 한 줄로 묶어서 추가
                    sb.AppendLine(string.Join(" ", chunk)); 
                }
    
                isAllMessage = true;
                message = sb.ToString();
                // 의도된 파티원 멘션만 허용 (@everyone/역할 멘션은 차단)
                allMessageMentions = MentionGuard.ForUsers(
                    party.Members[..Math.Min(party.Members.Count, party.MAX_COUNT_MEMBER)].Select(m => m.USER_ID));
                break;
            case Constant.EXPIRE_KEY:
                
                if (partyClass is { IsOwner: false, IsAdmin: false })
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = "❌ 파티장 또는 관리자만 만료시킬 수 있습니다.";
                    });
                    await Services.RespondMessageWithExpire(component);
                    return;
                }
                
                var confirmComponent = new ComponentBuilder()
                    .WithButton("예", $"{Constant.YES_BUTTON_KEY}_{partyKey}", ButtonStyle.Danger)
                    .WithButton("아니오", $"{Constant.NO_BUTTON_KEY}_{partyKey}", ButtonStyle.Secondary)
                    .Build();
                
                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = $"⚠️ **{party.DISPLAY_NAME}** 파티를 영구적으로 만료시키시겠습니까?\n만료된 파티는 복구할 수 없습니다.";
                    msg.Components = confirmComponent;
                    msg.AllowedMentions = MentionGuard.None;
                });
                _ = Services.RespondMessageWithExpire(component, time: 30);
                return;
            case Constant.PARTY_KEY:
                if (!await RequireOwnerOrAdminAsync(component, partyClass)) return;
                var renameModal = new ModalBuilder()
                    .WithTitle("파티 설정 변경")
                    .WithCustomId($"{Constant.SETTING_MODEL_KEY}_{partyKey}")
                    .AddTextInput("이름", "name", TextInputStyle.Short, 
                        placeholder: $"여기에 이름 입력", 
                        required: true,
                        value: party.DISPLAY_NAME,
                        minLength: 1,
                        maxLength: Constant.MAX_NAME_COUNT)
                    .AddTextInput("새로운 인원 수", "count", TextInputStyle.Short, 
                        placeholder: $"{1}-{Constant.MAX_COUNT}", 
                        required: true,
                        value: party.MAX_COUNT_MEMBER.ToString(),
                        minLength: 1,
                        maxLength: 3)
                    .Build();

                await component.RespondWithModalAsync(renameModal);
                return;
            case Constant.JOIN_AUTO_KEY:
                if (!await RequireOwnerOrAdminAsync(component, partyClass)) return;
                
                var selectMenuBuilder = new SelectMenuBuilder()
                    .WithCustomId($"{Constant.JOIN_AUTO_KEY}_{partyKey}")
                    .WithPlaceholder("추가할 유저를 선택하세요")
                    .WithMinValues(1)
                    .WithMaxValues(25)
                    .WithType(ComponentType.UserSelect);
                
                var ag = new ComponentBuilder()
                    .WithSelectMenu(selectMenuBuilder)
                    .Build();

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = $"⚠️ 추가할 유저를 선택하세요";
                    msg.Components = ag;
                });
                return;
            case Constant.KICK_KEY:
                if (!await RequireOwnerOrAdminAsync(component, partyClass)) return;
                componentBuilder = new ComponentBuilder();
                var members = partyEntity!.Members.ToList();
    
                // 25명 단위로 쪼개서 드롭다운을 여러 개 만듭니다.
                int pageSize = 25;
                int totalCount = members.Count;
                int pageCount = (int)Math.Ceiling((double)totalCount / pageSize);

                for (int i = 0; i < pageCount; i++)
                {
                    // 25명씩 리스트 자르기
                    var pageMembers = members.Skip(i * pageSize).Take(pageSize).ToList();
        
                    // 드롭다운 customId에 몇 번째 구역인지 구분 ID를 살짝 얹어줍니다.
                    var menuBuilder = new SelectMenuBuilder()
                        .WithCustomId($"{Constant.KICK_KEY}_{partyKey}_part{i}")
                        .WithPlaceholder($"강퇴 유저 선택 ({i * pageSize + 1} ~ {Math.Min((i + 1) * pageSize, totalCount)}번)");

                    // 최소/최대 선택 수 지정 (해당 구역 멤버 수 기준)
                    menuBuilder.WithMinValues(1);
                    menuBuilder.WithMaxValues(pageMembers.Count);

                    foreach (var member in pageMembers)
                    {
                        menuBuilder.AddOption(
                            label: member.USER_NICKNAME,
                            value: member.USER_ID.ToString()
                        );
                    }

                    // 💡 25명짜리 드롭다운을 컴포넌트에 한 줄씩 누적 추가
                    componentBuilder.WithSelectMenu(menuBuilder);
                }

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = $"⚠️ 강퇴할 유저를 선택하세요";
                    msg.Components = componentBuilder.Build();
                });
                return;
            case Constant.TEAM_KEY:
                if (partyClass.IsNone)
                {
                    await component.RespondAsync("❌ 파티원만 팀을 만들 수 있습니다.", ephemeral: true, allowedMentions: MentionGuard.None);
                    return;
                }
                if (party.Members.Count <= 0)
                {
                    await component.UpdateAsync(m =>
                    {
                        m.Content = "현재 인원이 1보다 작습니다.";
                        m.Components = null;
                    });
                    _ = Services.RespondMessageWithExpire(component);
                    return;
                }
                
                var maxCount = Math.Min(party.MemberOnly.Count, 10);
                
                var teamModal = new ModalBuilder()
                    .WithTitle("팀 만들기")
                    .WithCustomId($"{Constant.TEAM_KEY}_{partyKey}")
                    .AddTextInput("팀 갯수", "count", TextInputStyle.Short,
                        placeholder: $"{1}-{maxCount}",
                        required: true,
                        value: null,
                        minLength: 0,
                        maxLength: 10)
                    .Build();
                
                await component.RespondWithModalAsync(teamModal);
                await component.DeleteOriginalResponseAsync();
                return;
            
            case Constant.TEAM_AGAIN_KEY:
                if (partyClass.IsNone || partyClass.IsWater)
                {
                    await component.FollowupAsync("권한이 없어 팀을 새로 돌릴 수 없었습니다.", ephemeral: true, allowedMentions: MentionGuard.None);
                    return;
                }
                if (!CooldownGuard.TryAcquire($"team-again:{partyKey}", TimeSpan.FromSeconds(10), out var teamRemaining))
                {
                    await component.FollowupAsync($"팀 다시 만들기는 {Math.Ceiling(teamRemaining.TotalSeconds)}초 후에 다시 할 수 있습니다.", ephemeral: true, allowedMentions: MentionGuard.None);
                    return;
                }

                var teamMessage = await component.ModifyOriginalResponseAsync(m =>
                {
                    m.Content = "팀 새로 만들기 중입니다...";
                });
                
                if (int.TryParse(parts[3], out var createCount))
                {
                    await teamTool.Random(partyClass, party, teamMessage, parts[2], createCount);
                }
                return;
            case Constant.TEAM_REMOVE_KEY:
                if (partyClass.IsNone || partyClass.IsWater)
                {
                    await component.FollowupAsync("권한이 없어 팀을 삭제할 수 없습니다.", ephemeral: true, allowedMentions: MentionGuard.None);
                    return;
                }

                await component.DeleteOriginalResponseAsync();
                return;
            case Constant.PULLING_UP_KEY:
                if (partyClass is { IsOwner: false, IsAdmin: false, IsPartyMember: false })
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = "❌ 파티원, 파티장, 관리자만 끌어올릴 수 있습니다.";
                    });
                    await Services.RespondMessageWithExpire(component);
                    return;
                }
                if (!CooldownGuard.TryAcquire($"pull-up:{partyKey}", TimeSpan.FromSeconds(60), out var pullRemaining))
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = $"❌ 끌어올리기는 {Math.Ceiling(pullRemaining.TotalSeconds)}초 후에 다시 할 수 있습니다.";
                    });
                    await Services.RespondMessageWithExpire(component);
                    return;
                }
                var channel = component.Channel;
                var sendMessageAsync = await channel.SendMessageAsync("초기화 중입니다...", allowedMentions: MentionGuard.None);
                
                if (!await partyService.ChangeMessageId(party.MESSAGE_KEY, sendMessageAsync.Id))
                {
                    await sendMessageAsync.DeleteAsync();
                    _ = Services.RespondMessageWithExpire(component);
                    return;
                }

                var lastMessage = await channel.GetMessageAsync(party.MESSAGE_KEY);
                await lastMessage.DeleteAsync();

                party.MESSAGE_KEY = sendMessageAsync.Id;

                var updatedEmbed = await Services.UpdatedEmbed(party);
                var updatedComponent = Services.UpdatedComponent(party);
                
                await sendMessageAsync.ModifyAsync(m =>
                {
                    m.Embed = updatedEmbed;
                    m.Components = updatedComponent;
                    m.Content = "";
                });

                // await component.DeleteOriginalResponseAsync();
                return;
            case Constant.YES_BUTTON_KEY:
                if (!await RequireOwnerOrAdminAsync(component, partyClass)) return;
                if (await Services.ExpirePartyAsync(party, component.Channel))
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = $"✅ **{party.DISPLAY_NAME}** 파티를 만료시켰습니다.";
                        msg.Components = null;
                    });
                    _ = Services.RespondMessageWithExpire(component);
                    message = $"❌ {partyClass.UserRoleString}님이 파티를 만료시켰습니다.";
                    isAllMessage = true;
                }
                else
                {
                    await component.ModifyOriginalResponseAsync(msg =>
                    {
                        msg.Content = $"오류로 인하여 파티를 만료시키지 못하였습니다.";
                        msg.Components = null;
                    });
                    _ = Services.RespondMessageWithExpire(component);
                }
                break;
            case Constant.NO_BUTTON_KEY:
                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = "❌ 만료가 취소되었습니다.";
                    msg.Components = null;
                });
                _ = Services.RespondMessageWithExpire(component);
                return;
            case Constant.TIME_SETTING_KEY:
                if (!await RequireOwnerOrAdminAsync(component, partyClass)) return;
                await component.RespondWithModalAsync(BuildTimeModal(partyKey, party));
                return;
            case Constant.TIME_RETRY_KEY:
                if (!await RequireOwnerOrAdminAsync(component, partyClass)) return;
                // 시간 입력 오류 메시지에서 다시 시도: 오류 메시지를 지우고 시간 모달을 다시 연다
                await component.RespondWithModalAsync(BuildTimeModal(partyKey, party));
                await component.DeleteOriginalResponseAsync();
                return;
            case Constant.TIME_CLOSE_KEY:
                // InitCommands 기본 응답(UpdateAsync) 후 오류 메시지를 삭제한다
                await component.DeleteOriginalResponseAsync();
                return;
                case Constant.MOVE_OWNER_KEY:
                if (!await RequireOwnerOrAdminAsync(component, partyClass)) return;
                selectMenuBuilder = new SelectMenuBuilder()
                    .WithCustomId($"{Constant.MOVE_OWNER_KEY}_{partyKey}")
                    .WithPlaceholder("파티를 위임할 유저를 선택하세요")
                    .WithMinValues(1)
                    .WithMaxValues(1)
                    .WithType(ComponentType.UserSelect);
                
                ag = new ComponentBuilder()
                    .WithSelectMenu(selectMenuBuilder)
                    .Build();

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Content = $"⚠️ 파티를 위임할 유저를 선택하세요";
                    msg.Components = ag;
                });
                
                return;
                break;
                
        }

        party = await partyService.GetPartyEntityAsync(partyKey);

        if (party != null)
        {
            await Services.UpdateMessage(component, party, isAllMessage, message, allowedMentions: allMessageMentions);
            await Services.RespondMessageWithExpire(component, isAddSettingButton ? 20 : 10, message: message, addComponent: isAddSettingButton ? Services.GetSettingComponent() : null);
        }
    }


    // 생성 모달 시간 입력 실패 후 3지선다: pendingId 기준이라 파티 조회 없이 처리한다
    private async Task ProcessCreateFailActionAsync(SocketMessageComponent component, string action, string pendingId)
    {
        if (action == Constant.CREATE_OPEN_KEY)
        {
            // "파티열기": 시간 없이 그대로 공개한다
            if (!slashCommandServices.PeekPending(pendingId, out var createPending) || createPending is null
                || createPending.OwnerId != component.User.Id
                || !slashCommandServices.TakePending(pendingId, out createPending) || createPending is null)
            {
                await component.ModifyOriginalResponseAsync(m =>
                {
                    m.Content = "이미 처리되었거나 만료되었습니다. /파티 명령어로 다시 생성해주세요.";
                    m.Components = null;
                });
                return;
            }

            PartyEntity? openParty;
            try
            {
                openParty = await createPending.PartyTask.WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
                await component.ModifyOriginalResponseAsync(m =>
                {
                    m.Content = "파티 생성 중입니다. 잠시 후 기능 메뉴에서 시간을 설정해주세요.";
                    m.Components = null;
                });
                _ = Services.RespondMessageWithExpire(component);
                return;
            }

            if (openParty is null)
            {
                await component.ModifyOriginalResponseAsync(m =>
                {
                    m.Content = "파티 생성에 실패하였습니다.";
                    m.Components = null;
                });
                _ = Services.RespondMessageWithExpire(component);
                return;
            }

            await Services.UpdateMessage(component, openParty, false, "");

            if (openParty.Members.Count > 1)
            {
                if (openParty.Members.Count >= openParty.MAX_COUNT_MEMBER)
                {
                    var openOwner = await Services.client.GetUserAsync(createPending.OwnerId);
                    if (openOwner is not null)
                        Services.SendUserAlert(openParty, openOwner, Constant.JOIN_AUTO_KEY);
                }

                var openNotice = new StringBuilder();
                openNotice.AppendLine($"[**{openParty.DISPLAY_NAME}**]파티에서 아래의 파티원이 내정자로 선정되었습니다!");
                foreach (var member in openParty.Members)
                {
                    openNotice.AppendLine($"<@{member.USER_ID}> {member.USER_NICKNAME}님이 {ActionType.Join.Comment()}");
                }
                await component.Channel.SendMessageAsync(openNotice.ToString(), allowedMentions: MentionGuard.ForUsers(openParty.Members.Select(m => m.USER_ID)));
            }

            var openDone = "파티를 생성하였습니다! (시간 미지정)";
            if (openParty.EXPIRE_DATE.HasValue)
                openDone += $"\n만료: {openParty.EXPIRE_DATE:yyyy-MM-dd HH:mm} ({openParty.EXPIRE_DATE.Value.ToDiscordRelativeTimestamp()})";

            await component.ModifyOriginalResponseAsync(m =>
            {
                m.Content = openDone;
                m.Components = null;
            });
            _ = Services.RespondMessageWithExpire(component);
            return;
        }

        if (action == Constant.CREATE_RETRY_KEY)
        {
            // "다시 입력": 이전 입력을 되돌린 생성 모달을 다시 연다
            if (!slashCommandServices.PeekPending(pendingId, out var retryPending) || retryPending is null
                || retryPending.OwnerId != component.User.Id)
            {
                await component.RespondAsync("생성 정보가 만료되었습니다. /파티 명령어로 다시 생성해주세요.", ephemeral: true);
                return;
            }
            await component.RespondWithModalAsync(SlashCommandServices.BuildCreateTimeModal(
                pendingId,
                retryPending.LastStartInput,
                string.IsNullOrEmpty(retryPending.LastExpireInput)
                    ? ExtensionMethods.DefaultExpireDate().ToNaturalInput()
                    : retryPending.LastExpireInput));
            await component.DeleteOriginalResponseAsync();
            return;
        }

        // "파티취소": 준비 중이던 파티를 만료하고 대기 메시지를 정리한다
        if (!slashCommandServices.PeekPending(pendingId, out var cancelPending) || cancelPending is null
            || cancelPending.OwnerId != component.User.Id
            || !slashCommandServices.TakePending(pendingId, out cancelPending) || cancelPending is null)
        {
            await component.ModifyOriginalResponseAsync(m =>
            {
                m.Content = "이미 처리되었거나 만료되었습니다.";
                m.Components = null;
            });
            return;
        }

        PartyEntity? cancelParty = null;
        try
        {
            cancelParty = await cancelPending.PartyTask.WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            // 백그라운드 생성이 끝나지 않아도 DB행은 5분 후 자동 만료로 수거된다
        }

        if (cancelParty is not null)
        {
            await partyService.ExpirePartyAsync(cancelParty.MESSAGE_KEY);
            try
            {
                var cancelChannel = await Services.client.GetChannelAsync(cancelPending.ChannelId) as ISocketMessageChannel;
                var placeholder = cancelChannel is not null
                    ? await cancelChannel.GetMessageAsync(cancelParty.MESSAGE_KEY) as IUserMessage
                    : null;
                if (placeholder is not null)
                    await placeholder.DeleteAsync();
            }
            catch
            {
                // 정리 실패는 무시 (5분 후 자동 만료로 수거됨)
            }
        }

        await component.ModifyOriginalResponseAsync(m =>
        {
            m.Content = "파티 생성을 취소하였습니다.";
            m.Components = null;
        });
        _ = Services.RespondMessageWithExpire(component);
    }

    // 시간 설정 통합 모달 (시간 설정 버튼 + 입력 오류 재시도에서 공유)
    private static Modal BuildTimeModal(string partyKey, PartyEntity party)
    {
        var startPrefill = party.START_DATE ?? DateTime.Now.AddHours(1);
        return new ModalBuilder()
            .WithTitle(Constant.TIME_SETTING_KEY)
            .WithCustomId($"{Constant.DATE_MODAL_KEY}_{partyKey}_{Constant.DATE_MODAL_BOTH}")
            .AddTextDisplay(Constant.DATE_INPUT_EXAMPLES)
            .AddTextInput("시작 날짜/시간", Constant.DATE_INPUT_FIELD, TextInputStyle.Short,
                placeholder: Constant.DATE_INPUT_PLACEHOLDER,
                required: false,
                value: startPrefill.ToNaturalInput(),
                minLength: 0,
                maxLength: 100)
            .AddTextInput("만료 날짜/시간 (비워두면 없음)", Constant.DATE_INPUT_FIELD_EXPIRE, TextInputStyle.Short,
                placeholder: Constant.DATE_INPUT_PLACEHOLDER,
                required: false,
                value: party.EXPIRE_DATE.HasValue ? party.EXPIRE_DATE.Value.ToNaturalInput() : null,
                minLength: 0,
                maxLength: 100)
            .Build();
    }

    private async Task UserSetting(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        var user = component.User;

        IUserMessage? message = null;
            await component.UpdateAsync(mp => mp.Content = "작업 중...");
        


        var setting = await userService.GetUserSettingAsync(user.Id);

        switch (action)
        {
            case Constant.USER_ALERT_SETTING_OPEN_KEY:
                break;
            case Constant.USER_ALERT_ALL_FLAG:
                setting.ALL_ALERT_FLAG = !setting.ALL_ALERT_FLAG;
                break;
            case Constant.USER_ALERT_MY_PARTY_FULL_FLAG:
                setting.MY_PARTY_FULL_ALERT_FLAG = !setting.MY_PARTY_FULL_ALERT_FLAG;
                break;
            case Constant.USER_ALERT_MY_PARTY_JOIN_USER_FLAG:
                setting.MY_PARTY_JOIN_USER_ALERT_FLAG = !setting.MY_PARTY_JOIN_USER_ALERT_FLAG;
                break;
            case Constant.USER_ALERT_MY_PARTY_LEFT_USER_FLAG:
                setting.MY_PARTY_LEFT_USER_ALERT_FLAG = !setting.MY_PARTY_LEFT_USER_ALERT_FLAG;
                break;
            case Constant.USER_ALERT_JOIN_PARTY_TO_WAIT_FLAG:
                setting.JOIN_PARTY_TO_WAIT_FLAG = !setting.JOIN_PARTY_TO_WAIT_FLAG;
                break;
            case Constant.PARTY_START_TIME_ALERT_FLAG:
                setting.PARTY_START_TIME_ALERT_FLAG = !setting.PARTY_START_TIME_ALERT_FLAG;
                break;
            case Constant.CLOSE_KEY:
                try
                {
                    if (message != null)
                    {
                        await message.DeleteAsync();
                    }
                    else
                    {
                        await component.DeleteOriginalResponseAsync();
                    }
                }
                catch (Exception)
                {
                    // ignored
                }
                return;
        }

        if (action != Constant.USER_ALERT_SETTING_OPEN_KEY)
        {
            await userService.SetUserSettingAsync(setting);
        }

        var embed = BuildAlertSettingEmbed(setting);
        var com = GetOptionComponent(setting);

        if (message != null)
        {
            await message.ModifyAsync(mp =>
            {
                mp.Content = null;
                mp.Embed = embed;
                mp.Components = com;
            });
        }
        else
        {
            await component.ModifyOriginalResponseAsync(mp =>
            {
                mp.Content = null;
                mp.Embed = embed;
                mp.Components = com;
            });
        }
    }

    private static Embed BuildAlertSettingEmbed(UserSettingEntity entity)
    {
        var eb = new EmbedBuilder()
            .WithTitle("🔔 알림 설정")
            .WithDescription("아래 버튼을 누르면 해당 알림이 **켜지거나 꺼집니다.**\n초록색 = 켜짐, 빨간색 = 꺼짐")
            .WithColor(entity.ALL_ALERT_FLAG ? Color.Green : Color.Blue)
            .WithFooter("버튼을 누르면 즉시 반영됩니다.")
            .AddField(Constant.USER_ALERT_ALL_FLAG, entity.ALL_ALERT_FLAG ? "✅ 켜짐" : "❌ 꺼짐", true)
            .AddField(Constant.PARTY_START_TIME_ALERT_FLAG, entity.PARTY_START_TIME_ALERT_FLAG ? "✅ 켜짐" : "❌ 꺼짐", true)
            .AddField(Constant.USER_ALERT_MY_PARTY_FULL_FLAG, entity.MY_PARTY_FULL_ALERT_FLAG ? "✅ 켜짐" : "❌ 꺼짐", true)
            .AddField(Constant.USER_ALERT_JOIN_PARTY_TO_WAIT_FLAG, entity.JOIN_PARTY_TO_WAIT_FLAG ? "✅ 켜짐" : "❌ 꺼짐", true)
            .AddField(Constant.USER_ALERT_MY_PARTY_JOIN_USER_FLAG, entity.MY_PARTY_JOIN_USER_ALERT_FLAG ? "✅ 켜짐" : "❌ 꺼짐", true)
            .AddField(Constant.USER_ALERT_MY_PARTY_LEFT_USER_FLAG, entity.MY_PARTY_LEFT_USER_ALERT_FLAG ? "✅ 켜짐" : "❌ 꺼짐", true);
        return eb.Build();
    }

    private MessageComponent GetOptionComponent(UserSettingEntity entity)
    {
        var b = new ComponentBuilder();
        var key = Constant.USER_ALERT_SETTING_KEY;

        b.WithButton(Constant.USER_ALERT_ALL_FLAG, $"{key}_{Constant.USER_ALERT_ALL_FLAG}", GetButtonStyle(entity.ALL_ALERT_FLAG), row: 0);

        if (entity.ALL_ALERT_FLAG)
        {
            b.WithButton(Constant.PARTY_START_TIME_ALERT_FLAG, $"{key}_{Constant.PARTY_START_TIME_ALERT_FLAG}", GetButtonStyle(entity.PARTY_START_TIME_ALERT_FLAG), row: 1);
            b.WithButton(Constant.USER_ALERT_MY_PARTY_FULL_FLAG, $"{key}_{Constant.USER_ALERT_MY_PARTY_FULL_FLAG}", GetButtonStyle(entity.MY_PARTY_FULL_ALERT_FLAG), row: 1);
            b.WithButton(Constant.USER_ALERT_JOIN_PARTY_TO_WAIT_FLAG, $"{key}_{Constant.USER_ALERT_JOIN_PARTY_TO_WAIT_FLAG}", GetButtonStyle(entity.JOIN_PARTY_TO_WAIT_FLAG), row: 1);
            b.WithButton(Constant.USER_ALERT_MY_PARTY_JOIN_USER_FLAG, $"{key}_{Constant.USER_ALERT_MY_PARTY_JOIN_USER_FLAG}", GetButtonStyle(entity.MY_PARTY_JOIN_USER_ALERT_FLAG), row: 2);
            b.WithButton(Constant.USER_ALERT_MY_PARTY_LEFT_USER_FLAG, $"{key}_{Constant.USER_ALERT_MY_PARTY_LEFT_USER_FLAG}", GetButtonStyle(entity.MY_PARTY_LEFT_USER_ALERT_FLAG), row: 2);
        }

        b.WithButton("설정 닫기", $"{key}_{Constant.CLOSE_KEY}", ButtonStyle.Secondary, row: 3);

        return b.Build();
    }

    private static ButtonStyle GetButtonStyle(bool b)
    {
        return b ? ButtonStyle.Success : ButtonStyle.Danger;
    }
}