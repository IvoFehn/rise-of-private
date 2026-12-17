using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

// Own rule local-lgim-v1: local LGIM chat server (kingdom room, alliance group,
// private peer chat) for the original client's lgim.dll transport.
public sealed class LocalLgimServer(LocalLgimStore store,ILogger? logger=null)
{
    private readonly ConcurrentDictionary<LgimSession,byte> _sessions=new();
    private readonly SemaphoreSlim _slots=new(256);
    private static readonly HashSet<int> AllowedContent=[Lgim.ContentText,Lgim.ContentCustom,11,12]; // core-100: Custom 10 = share cards
    public static bool ContentAllowed(LocalChatMedia? media,long character,int convType,int kind,string content)=>
        kind is 2 or 3?media?.CanSend(character,convType,kind,content)==true:AllowedContent.Contains(kind);
    public bool Online(long character)=>_sessions.Keys.Any(s=>s.User?.Character==character);

    public async Task RunAsync(TcpListener listener,CancellationToken token)
    {
        var running=new ConcurrentDictionary<Task,byte>();
        {var notices=NoticeLoopAsync(token);running.TryAdd(notices,0);} // group conversation changes (+ optional notices)
        try
        {
            while(!token.IsCancellationRequested)
            {
                var client=await listener.AcceptTcpClientAsync(token);
                if(!await _slots.WaitAsync(0,token)){client.Dispose();continue;}
                Task task=null!;
                task=Task.Run(async()=>{try{await HandleAsync(client,token);}finally{_slots.Release();running.TryRemove(task,out _);}},CancellationToken.None);
                running.TryAdd(task,0);
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        finally
        {
            foreach(var s in _sessions.Keys)s.Close();
            await Task.WhenAll(running.Keys);
        }
    }

    // Own rule (memberNotices): a join/leave of the alliance becomes a text message of the member
    // in the alliance group (persisted, nonce = -event id) and is pushed to the online members.
    private long _noticeCursor=-1;
    private async Task NoticeLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while(await timer.WaitForNextTickAsync(token)){await PushConvChangesAsync();await PostNoticesAsync();}
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception error) when(error is Npgsql.NpgsqlException or InvalidDataException){logger?.LogError("LGIM member notices failed: {ErrorType}",error.GetType().Name);}
    }
    // The client adds the alliance group conversation only from PULL_CONVS (login) or a CONV_UPDATE_PUSH
    // (LGIMHelperConv.HandleConvUpdatePush -> LIMOnConvUpdatePush: convs_add / convs_remove); a new
    // ApiChatGroupsNtf re-pulls conversations only for changed room ids (LilithChatSDKHandler.HandleGroupsNtf).
    // So joining/founding pushes convs_add, leaving/kick/disband convs_remove to that member's sessions.
    private long _convCursor=-1;
    public async Task<int> PushConvChangesAsync()
    {
        if(_convCursor<0){_convCursor=store.ConvWatermark();return 0;} // no replay of old changes
        var pushed=0;
        foreach(var n in store.ConvChanges(_convCursor))
        {
            _convCursor=n.EventId;
            var me=store.User(n.Character);
            var add=n.Kind is "lgim_join" or "lgim_conv_add";
            // Only the current state is announced (a later opposite change follows in its own row).
            if(me is null || add!=(me.Alliance==n.Alliance))continue;
            var push=ConvUpdate(add?store.Conv(me.Character,Lgim.ConvGroup,n.Alliance,me.AllianceName):null,add?0:n.Alliance);
            foreach(var s in _sessions.Keys)if(s.User?.Character==n.Character){await s.SendAsync(push);pushed++;}
        }
        return pushed;
    }
    private static byte[] ConvUpdate(LgimConv? added,long removedGroup)=>new PbWriter().Long(Lgim.FType,Lgim.ConvUpdatePush).Message(Lgim.FConvUpdatePush,u=>
    {
        if(added is not null)u.Message(1,i=>WriteConv(i,added));
        if(removedGroup!=0)u.Message(2,s=>s.Long(1,removedGroup).Long(2,Lgim.ConvGroup));
    }).ToArray();

    public async Task<int> PostNoticesAsync()
    {
        if(store.Settings.Notices is not {} texts)return 0;
        if(_noticeCursor<0){_noticeCursor=store.NoticeWatermark();return 0;} // no replay of old changes
        var posted=0;
        foreach(var n in store.Notices(_noticeCursor))
        {
            _noticeCursor=n.EventId;
            if(store.User(n.Character) is not {} user)continue;
            var content=(n.Kind=="lgim_join"?texts.Join:texts.Leave).Replace("{name}",user.Name,StringComparison.Ordinal);
            if(content.Length>store.Settings.MaxLength)content=content[..store.Settings.MaxLength];
            var (message,created)=store.Send(n.Character,Lgim.ConvGroup,n.Alliance,Lgim.ContentText,content,"",-n.EventId);
            if(!created)continue;
            var members=store.AllianceMembers(n.Alliance).ToHashSet();var push=Push(message);
            foreach(var s in _sessions.Keys)if(s.User is {} u && members.Contains(u.Character))await s.SendAsync(push);
            posted++;
        }
        return posted;
    }

    private sealed class LgimSession(TcpClient client)
    {
        private readonly SemaphoreSlim _write=new(1,1);
        public NetworkStream Stream { get; }=client.GetStream();
        public LgimUser? User { get; set; }
        public string Sid { get; }=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        public async Task SendAsync(byte[] payload)
        {
            var frame=LgimFrame.Encode(payload);
            await _write.WaitAsync();
            try{await Stream.WriteAsync(frame);}
            catch(Exception error) when(error is IOException or ObjectDisposedException or SocketException){Close();}
            finally{_write.Release();}
        }
        public void Close(){try{client.Dispose();}catch(ObjectDisposedException){}}
    }

    private async Task HandleAsync(TcpClient client,CancellationToken token)
    {
        client.NoDelay=true;
        var session=new LgimSession(client);_sessions.TryAdd(session,0);
        try
        {
            while(!token.IsCancellationRequested)
            {
                // Login within 30 s; afterwards the client heartbeat keeps the session (timeout 180 s).
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(session.User is null?TimeSpan.FromSeconds(30):TimeSpan.FromSeconds(180));
                var payload=await LgimFrame.ReadAsync(session.Stream,idle.Token);
                if(payload is null)break;
                if(!await DispatchAsync(session,Pb.Parse(payload)))break;
            }
        }
        catch(Exception error) when(error is IOException or OperationCanceledException or InvalidDataException or EndOfStreamException or ObjectDisposedException or SocketException){}
        catch(Exception error){logger?.LogError("LGIM session failed: {ErrorType}",error.GetType().Name);}
        finally{_sessions.TryRemove(session,out _);session.Close();}
    }

    // ---- packs ----
    private byte[] Response(int type,int seq,int error,Action<PbWriter>? body=null)
    {
        var w=new PbWriter().Long(Lgim.FType,type)
            .Message(Lgim.FResult,r=>r.Long(1,seq).Long(2,error).String(3,error==0?null:"local-lgim:"+error).Long(4,store.Now));
        var field=Lgim.ResponseField(type);
        if(body is not null && field!=0 && error==0)w.Message(field,body);
        return w.ToArray();
    }
    private static void WriteMessage(PbWriter w,LgimMessage m)=>w
        .Long(1,m.ConvType).Long(2,1).Long(3,m.WireSender).Long(4,m.ConvType).Long(5,m.WireTarget).Long(6,m.ContentType)
        .String(7,m.Content).String(8,m.Ext).Long(9,m.Created).Long(10,m.Seq);
    private static byte[] Push(LgimMessage m)=>new PbWriter().Long(Lgim.FType,Lgim.ChatMessagePush).Message(Lgim.FPush,p=>p
        .Long(1,m.ConvType).Long(2,m.WireSender).Long(3,m.WireTarget).Long(4,m.Seq).String(5,m.Content).Long(6,m.Created)
        .Long(7,m.ContentType).String(9,m.Ext)).ToArray();

    private async Task<bool> DispatchAsync(LgimSession session,Pb pack)
    {
        var type=pack.Int(Lgim.FType);var seq=pack.Message(Lgim.FClientInfo)?.Int(1)??0;
        if(type==Lgim.Login)return await LoginAsync(session,pack,seq);
        if(type==Lgim.ChatMessagePushAck)return true;
        if(session.User is null){await session.SendAsync(Response(type+1,seq,Lgim.TokenInvalid));return false;}
        // Current kingdom/alliance for every request (joins/leaves take effect at once).
        var me=store.User(session.User.Character);
        if(me is null){await session.SendAsync(Response(type+1,seq,Lgim.PlayerNotExists));return false;}
        session.User=me;
        switch(type)
        {
            case Lgim.Logoff:return false;
            case Lgim.Heartbeat:await session.SendAsync(Response(Lgim.HeartbeatResp,seq,0,_=>{}));return true;
            case Lgim.Echo:
            {
                var echo=pack.Message(Lgim.FEcho);
                await session.SendAsync(Response(Lgim.EchoResp,seq,0,w=>{if(echo is not null)foreach(var n in new[]{1,2,4})w.Long(n,echo.Long(n));w.String(3,echo?.String(3));}));
                return true;
            }
            case Lgim.PullConvs:await session.SendAsync(Response(Lgim.PullConvsResp,seq,0,w=>Convs(w,me)));return true;
            case Lgim.PullMessage:await session.SendAsync(Response(Lgim.PullMessageResp,seq,0,w=>Pull(w,me,pack.Message(Lgim.FPull))));return true;
            case Lgim.MarkRead:
                foreach(var item in pack.Message(Lgim.FMarkRead)?.Messages(2)??[])
                    if(Allowed(me,item.Int(1),item.Long(2)))store.MarkRead(me.Character,item.Int(1),item.Long(2),item.Long(3));
                await session.SendAsync(Response(Lgim.MarkReadResp,seq,0,_=>{}));return true;
            case Lgim.PullUsers:await session.SendAsync(Response(Lgim.PullUsersResp,seq,0,w=>Users(w,pack.Message(Lgim.FPullUsers))));return true;
            case Lgim.SendMessage:await SendAsync(session,me,pack.Message(Lgim.FSendMsg),seq);return true;
            // ---- block list (local-lgim-v2) ----
            case Lgim.BlacksGet:
                await session.SendAsync(Response(Lgim.BlacksGetResp,seq,0,w=>w.Packed(1,store.Blocks(me.Character).Select(c=>LocalAllianceStore.PlayerIdBase+c))));
                return true;
            case Lgim.BlackAdd:
            case Lgim.BlackRemove:
            {
                var add=type==Lgim.BlackAdd;
                var other=(pack.Message(add?Lgim.FBlackAdd:Lgim.FBlackRemove)?.Long(2)??0)-LocalAllianceStore.PlayerIdBase;
                var error=other<=0 || other==me.Character || store.User(other) is null?Lgim.PlayerNotExists:0;
                bool changed=false;
                if(error==0)
                {
                    try{changed=add?store.Block(me.Character,other):store.Unblock(me.Character,other);}
                    catch(InvalidOperationException){error=Lgim.BlackLimit;}
                }
                await session.SendAsync(Response(add?Lgim.BlackAddResp:Lgim.BlackRemoveResp,seq,error));
                if(error==0 && changed)await RelationPushAsync(me.Character,add,other);
                return true;
            }
            case Lgim.BlackExists:
            {
                var q=pack.Message(Lgim.FBlackExists);var other=(q?.Long(2)??0)-LocalAllianceStore.PlayerIdBase;
                var exists=other>0 && (q!.Bool(3)?store.IsBlocked(other,me.Character):store.IsBlocked(me.Character,other));
                await session.SendAsync(Response(Lgim.BlackExistsResp,seq,0,w=>w.Bool(1,exists)));
                return true;
            }
            // ---- translation off (local-lgim-v2): the "translation" is the original text ----
            case Lgim.Translate:
                await session.SendAsync(Response(Lgim.TranslateResp,seq,0,w=>w.String(1,pack.Message(Lgim.FTranslate)?.String(2))));
                return true;
            case Lgim.BulkTranslate:
            {
                var texts=pack.Message(Lgim.FBulkTranslate)?.Strings(2)??[];
                await session.SendAsync(Response(Lgim.BulkTranslateResp,seq,0,w=>{foreach(var t in texts)w.Repeated(1,t);}));
                return true;
            }
            // ---- conversation settings (local-lgim-v2): stored per player, restored by PULL_CONVS ----
            case Lgim.ConvSetMute:case Lgim.ConvSetPinned:case Lgim.ConvSetAutoTranslate:case Lgim.ConvDiscard:case Lgim.ConvSetHide:
            {
                var (field,flag)=type switch
                {
                    Lgim.ConvSetMute=>(Lgim.FConvSetMute,"muted"),Lgim.ConvSetPinned=>(Lgim.FConvSetPinned,"pinned"),
                    Lgim.ConvSetAutoTranslate=>(Lgim.FConvSetAutoTranslate,"auto_translate"),Lgim.ConvDiscard=>(Lgim.FConvDiscard,"hidden"),_=>(Lgim.FConvSetHide,"hidden")
                };
                var q=pack.Message(field);var convType=q?.Int(3)??0;var convId=q?.Long(2)??0;
                var error=q is not null && Allowed(me,convType,convId)?0:Lgim.ParamInvalid;
                // core-100: CONV_DISCARD always hides (and unpins), whatever is_delete says; CONV_SET_HIDE follows its flag.
                var value=type==Lgim.ConvDiscard || q!.Bool(4);
                if(error==0 && type==Lgim.ConvDiscard)store.Discard(me.Character,convType,convId);
                else if(error==0)store.SetFlag(me.Character,convType,convId,flag,value);
                if(error==0)logger?.LogInformation("LGIM conversation {Flag}={Value} by character {Character}: type {ConvType} conv {ConvId}",
                    type==Lgim.ConvDiscard?"discard":flag,value,me.Character,convType,convId);
                await session.SendAsync(Response(type+1,seq,error));
                return true;
            }
            // ---- language channels (local-lgim-v2, lgim.languageChannels) ----
            case Lgim.LanguageChannelsGet:
                await session.SendAsync(Response(Lgim.LanguageChannelsGetResp,seq,0,w=>
                {
                    foreach(var ch in store.Settings.LanguageChannels)
                    {
                        var online=store.LanguageMembers(ch.ConvId).Count(Online);
                        w.Message(1,c=>c.Long(1,ch.ConvId).Long(2,Lgim.ConvLanguage).String(3,ch.Name).String(4,ch.Lang).String(5,"0").Long(6,ch.Index).Long(7,online).Long(9,1));
                    }
                }));
                return true;
            case Lgim.LanguageChannelJoin:case Lgim.LanguageChannelSwitch:case Lgim.LanguageChannelQuit:
            {
                var q=pack.Message(type switch{Lgim.LanguageChannelJoin=>Lgim.FLanguageChannelJoin,Lgim.LanguageChannelSwitch=>Lgim.FLanguageChannelSwitch,_=>Lgim.FLanguageChannelQuit});
                var conv=q?.Long(2)??0;var old=store.LanguageChannel(me.Character);
                var target=store.Settings.LanguageChannels.FirstOrDefault(c=>c.ConvId==conv);
                var error=type==Lgim.LanguageChannelQuit?(old==conv?0:Lgim.ChannelNotFound):target is null?Lgim.ChannelNotFound:0;
                if(error==0)
                {
                    if(type==Lgim.LanguageChannelQuit)store.QuitLanguage(me.Character);else store.JoinLanguage(me.Character,conv);
                }
                await session.SendAsync(Response(type+1,seq,error));
                if(error==0)
                {
                    var added=type==Lgim.LanguageChannelQuit || old==conv?null:store.Conv(me.Character,Lgim.ConvLanguage,conv,target!.Name);
                    var removed=type==Lgim.LanguageChannelQuit?old:old is long o && o!=conv?o:null;
                    if(added is not null || removed is not null)
                    {
                        var push=new PbWriter().Long(Lgim.FType,Lgim.ConvUpdatePush).Message(Lgim.FConvUpdatePush,u=>
                        {
                            if(added is not null)u.Message(1,i=>WriteConv(i,added));
                            if(removed is long r)u.Message(2,s=>s.Long(1,r).Long(2,Lgim.ConvLanguage));
                        }).ToArray();
                        foreach(var s in _sessions.Keys)if(s.User?.Character==me.Character)await s.SendAsync(push);
                    }
                }
                return true;
            }
            // Custom group channels are not implemented. An empty answer would make LGIMHelperChannel.impFillChannelInfo index nil
            // (client Lua error), so these answer ErrCodeChannelNotFound (608).
            case Lgim.ChannelCreate:case Lgim.ChannelQuit:case Lgim.ChannelDestroy:case Lgim.ChannelGet:case Lgim.ChannelSet:
            case Lgim.ChannelMembersAdd:case Lgim.ChannelMembersRemove:case Lgim.ChannelDismiss:
                await session.SendAsync(Response(type+1,seq,Lgim.ChannelNotFound));
                return true;
        }
        // Other features of the SDK (friends, topics, voice ...) are not implemented: empty success.
        await session.SendAsync(Response(type+1,seq,0));
        return true;
    }

    // RELATION_UPDATE_PUSH (103, field 24) to every session of the character: blacks_add (PBIMUserSnapInfo) / blacks_remove (uid).
    private async Task RelationPushAsync(long character,bool add,long other)
    {
        var u=store.User(other);
        var push=new PbWriter().Long(Lgim.FType,Lgim.RelationUpdatePush).Message(Lgim.FRelationUpdatePush,p=>
        {
            if(add)p.Message(3,s=>s.Long(1,LocalAllianceStore.PlayerIdBase+other).String(2,u is null?null:LocalAvatar.Split(u.AvatarString).Avatar??u.Avatar).String(3,u?.Name));
            else p.Packed(4,[LocalAllianceStore.PlayerIdBase+other]);
        }).ToArray();
        foreach(var s in _sessions.Keys)if(s.User?.Character==character)await s.SendAsync(push);
    }

    private async Task<bool> LoginAsync(LgimSession session,Pb pack,int seq)
    {
        var login=pack.Message(Lgim.FLogin);
        var character=store.VerifyToken(login?.String(28),login?.Long(3)??0);
        var user=character is long c?store.User(c):null;
        if(user is null)
        {
            logger?.LogInformation("LGIM login refused");
            await session.SendAsync(Response(Lgim.LoginResp,seq,Lgim.TokenInvalid));return false;
        }
        session.User=user;
        // CK1/CK2 stay 0: the client then never calls LGIMHandler.LGIMEncryptInit (plain PBIMPack frames).
        await session.SendAsync(Response(Lgim.LoginResp,seq,0,w=>w.String(2,session.Sid).String(4,login!.String(28))));
        logger?.LogInformation("LGIM login of character {Character}",user.Character);
        return true;
    }

    private bool Allowed(LgimUser me,int convType,long convId)=>convType switch
    {
        Lgim.ConvRoom=>convId==me.Kingdom,
        Lgim.ConvGroup=>me.Alliance!=0 && convId==me.Alliance,
        Lgim.ConvPeer=>convId>LocalAllianceStore.PlayerIdBase && convId!=me.Wire,
        Lgim.ConvLanguage=>store.Settings.LanguageChannels.Length>0 && store.LanguageChannel(me.Character)==convId,
        _=>false
    };

    private void Convs(PbWriter w,LgimUser me)
    {
        var convs=new List<LgimConv>{store.Conv(me.Character,Lgim.ConvRoom,me.Kingdom,"Kingdom "+me.Kingdom)};
        if(me.Alliance!=0)convs.Add(store.Conv(me.Character,Lgim.ConvGroup,me.Alliance,me.AllianceName));
        foreach(var other in store.Peers(me.Character))
            if(store.User(other) is {} peer)convs.Add(store.Conv(me.Character,Lgim.ConvPeer,peer.Wire,peer.Name));
        if(store.Settings.LanguageChannels.Length>0 && store.LanguageChannel(me.Character) is long lang &&
           store.Settings.LanguageChannels.FirstOrDefault(c=>c.ConvId==lang) is {} channel)
            convs.Add(store.Conv(me.Character,Lgim.ConvLanguage,lang,channel.Name));
        // local-lgim-v2: stored settings; a discarded private conversation stays hidden until a newer message arrives.
        var muted=new List<long>();var auto=new List<(long Conv,bool On)>();
        foreach(var c in convs)
        {
            var flags=store.Flags(me.Character,c.ConvType,c.ConvId);
            if(c.ConvType==Lgim.ConvPeer && flags.HiddenAt>0 && c.Last<=flags.HiddenAt)continue;
            if(flags.Muted && c.ConvType==Lgim.ConvPeer)muted.Add(c.ConvId);
            if(flags.AutoTranslate)auto.Add((c.ConvId,true));
            w.Message(1,i=>{WriteConv(i,c);i.Bool(19,flags.Pinned).Bool(20,flags.Muted).Bool(31,flags.AutoTranslate);});
        }
        w.Packed(2,muted);
        foreach(var (conv,on) in auto)w.Message(3,e=>e.Long(1,conv).Bool(2,on));
    }
    // PBIMConvInfo (PULL_CONVS_RESP.convs and CONV_UPDATE_PUSH.convs_add).
    private static void WriteConv(PbWriter i,LgimConv c)
    {
        var m=c.LastMessage;
        i.String(2,m?.Content).String(3,m?.Ext).Long(4,m?.ContentType??0).Long(5,c.Base).Long(7,c.ConvId).Long(8,c.Last)
         .Long(9,c.LastRead).Long(10,c.ConvType).String(11,c.Name).Long(12,m?.WireSender??0).Long(13,c.ConvId)
         .Long(14,m?.Created??0).Long(15,c.ConvType).Long(16,Math.Max(0,c.Last-c.LastRead));
    }

    private void Pull(PbWriter w,LgimUser me,Pb? request)
    {
        foreach(var range in request?.Messages(2)??[])
        {
            var convType=range.Int(1);var convId=range.Long(2);
            var (messages,more)=Allowed(me,convType,convId)?store.Messages(convType,convId,me.Character,range.Long(3),range.Long(4)):([],false);
            w.Message(2,list=>
            {
                foreach(var m in messages)list.Message(1,x=>WriteMessage(x,m));
                list.Long(2,convType).Long(3,convId).Bool(4,more);
                if(messages.Length>0)list.Long(6,messages[0].Seq).Long(7,messages[^1].Seq);
            });
        }
    }

    private void Users(PbWriter w,Pb? request)
    {
        foreach(var id in (request?.Longs(1)??[]).Distinct().Take(100))
        {
            if(id<=LocalAllianceStore.PlayerIdBase || store.User(id-LocalAllianceStore.PlayerIdBase) is not {} u)continue;
            w.Message(2,d=>
            {
                // PBIMUserSnapInfo{1 uid,2 avatar_url,3 nickname} (lgim_message_binary.ls descriptor); LGIMHelperUser proto 5
                // reads avatar_url for the chat head. Own rule local-avatar-v1: civilization default avatar; local-avatars-v1:
                // the chosen avatar and PBIMUserDetailInfo{2 avatar_frame_url} (frame URL or "null" for avatars with own frame).
                var avatar=u.AvatarString;var (face,frame)=LocalAvatar.Split(avatar);
                d.Message(1,s=>s.Long(1,u.Wire).String(2,face??u.Avatar).String(3,u.Name));
                if(frame is not null)d.String(2,frame);
                if(u.Alliance!=0)d.Message(7,g=>g.Long(1,u.Alliance).String(2,u.AllianceName).String(3,u.AllianceAbbr));
                d.Message(8,k=>k.Long(2,u.Kingdom).Long(4,u.Kingdom));
                d.Bool(9,Online(u.Character));
            });
        }
    }

    private async Task SendAsync(LgimSession session,LgimUser me,Pb? request,int seq)
    {
        if(request is null){await session.SendAsync(Response(Lgim.SendMessageResp,seq,Lgim.ParamInvalid));return;}
        var convType=request.Int(2);var convId=request.Long(6);var contentType=request.Int(7);
        var content=request.String(8);var ext=request.String(9);var nonce=request.Long(12);
        int error=0;
        if(request.Bool(13))error=Lgim.SendNotAllowed;                              // recall: not implemented
        else if(!Allowed(me,convType,convId))error=convType==Lgim.ConvPeer?Lgim.PlayerNotExists:Lgim.AsChannelInvalid;
        else if(convType==Lgim.ConvPeer && store.User(convId-LocalAllianceStore.PlayerIdBase) is null)error=Lgim.PlayerNotExists;
        else if(convType==Lgim.ConvPeer && store.IsBlocked(me.Character,convId-LocalAllianceStore.PlayerIdBase))error=Lgim.UserBlackExists;   // local-lgim-v2
        else if(convType==Lgim.ConvPeer && store.IsBlocked(convId-LocalAllianceStore.PlayerIdBase,me.Character))error=Lgim.TargetBlackExists;
        else if(!ContentAllowed(store.Media,me.Character,convType,contentType,content))error=Lgim.SendNotAllowed;
        // core-100: share cards (Custom 10) carry a JSON card longer than the text limit (own limit 4096 chars).
        else if(string.IsNullOrWhiteSpace(content) || contentType is not (2 or 3) && content.Length>(contentType==Lgim.ContentCustom?Lgim.ContentCustomMax:store.Settings.MaxLength))error=Lgim.LengthLimit;
        else if(Encoding.UTF8.GetByteCount(ext)>4096)error=Lgim.ContentTooLarge;
        if(error!=0){await session.SendAsync(Response(Lgim.SendMessageResp,seq,error));return;}
        var (message,created)=store.Send(me.Character,convType,convId,contentType,content,ext,nonce);
        await session.SendAsync(Response(Lgim.SendMessageResp,seq,0,w=>w.Long(2,message.Created).Long(3,message.Seq).Long(6,nonce)));
        if(!created)return;
        HashSet<long> recipients=convType switch
        {
            Lgim.ConvGroup=>store.AllianceMembers(me.Alliance).ToHashSet(),
            Lgim.ConvPeer=>[me.Character,convId-LocalAllianceStore.PlayerIdBase],
            Lgim.ConvLanguage=>store.LanguageMembers(convId),
            _=>[]
        };
        var push=Push(message);
        // local-lgim-v2: characters that blocked the sender get no push (history stays readable).
        var blockedBy=store.BlockedBy(me.Character);
        foreach(var other in _sessions.Keys)
        {
            if(other.User is {} b && blockedBy.Contains(b.Character))continue;
            if(other==session && !store.Settings.EchoToSender || other.User is not {} u)continue; // echo: local-alliance-v3
            if(convType==Lgim.ConvRoom?u.Kingdom==convId:recipients.Contains(u.Character))await other.SendAsync(push);
        }
    }
}

public sealed class LocalLgimService(ILogger<LocalLgimService> logger,LocalLgimStore store):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var s=store.Settings;
        var listener=new TcpListener(IPAddress.Parse(s.BindHost),s.Port);
        listener.Start();
        logger.LogInformation("LGIM chat listening on {Host}:{Port} ({Revision})",s.BindHost,s.Port,s.Revision);
        try{await new LocalLgimServer(store,logger).RunAsync(listener,stoppingToken);}
        finally{listener.Stop();}
    }
}

// ApiLoginAck: chat address, LGIM type and personal token (instead of the empty defaults).
public sealed class LocalLgimWire(VersionedProtocolAdapter protocol,LocalLgimStore store)
{
    public byte[] Prepare(byte[] bytes,INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || bytes.Length==0)return bytes;
        long me;try{me=LocalAllianceWire.Owner(actor).Character;}catch(UnauthorizedAccessException){return bytes;}
        return Prepare(bytes,me);
    }
    public byte[] Prepare(byte[] bytes,long me)
    {
        var frames=new List<(VersionedProtocolAdapter.GatewayFrame Frame,int Offset,int Length)>();
        try
        {
            var at=0;
            while(at<bytes.Length)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)return bytes;
                frames.Add((frame,at,consumed));at+=consumed;
            }
        }
        catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or FormatException){return bytes;}
        if(!frames.Any(x=>x.Frame.ApiName=="ApiLoginAck"))return bytes;
        using var output=new MemoryStream();
        foreach(var (frame,offset,length) in frames)
        {
            var original=bytes.AsSpan(offset,length);
            output.Write(frame.ApiName=="ApiLoginAck"?Patch(frame,original,me)??original.ToArray():original.ToArray());
        }
        return output.ToArray();
    }
    private byte[]? Patch(VersionedProtocolAdapter.GatewayFrame frame,ReadOnlySpan<byte> original,long me)
    {
        if(frame.Fields is null || frame.ApiName is null)return null;
        var fields=frame.Fields.ToDictionary(p=>p.Key,p=>p.Value);
        // Only an exactly reproducible reply is rewritten; no unknown field can be lost.
        if(!protocol.Frame(frame.ApiName,fields).AsSpan().SequenceEqual(original))return null;
        var s=store.Settings;var token=store.IssueToken(me);
        fields["ChatToken"]=token;fields["LgPersonalChatToken"]=token;
        fields["LgChatAddr"]=new Dictionary<string,object?>{["ChatAddr"]=new[]{s.AdvertiseHost+":"+s.Port},["NameSpace"]=s.NameSpace};
        fields["ImType"]=2; // .ChatServerType Lg
        return protocol.Frame(frame.ApiName,fields);
    }
}
