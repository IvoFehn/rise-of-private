public sealed partial class LocalGatewayDispatcher
{
    private static Dictionary<string, object?> Position(float x, float y) => new() { ["X"] = x, ["Y"] = y };

    private byte[] PreviewMarchPath(VersionedProtocolAdapter.GatewayFrame request)
    {
        var f = request.Fields!;
        var p = MapPlacement();
        bool At(object? value, float x, float y) => value is Dictionary<string, object?> pos &&
            pos.GetValueOrDefault("X") is float px && float.IsFinite(px) && Math.Abs(px - x) <= .01f &&
            pos.GetValueOrDefault("Y") is float py && float.IsFinite(py) && Math.Abs(py - y) <= .01f;
        var valid = f.GetValueOrDefault("SrcCharId") is long src && src == NativePlayerId &&
            f.GetValueOrDefault("DstCharId") is long dst && dst == 2 &&
            f.GetValueOrDefault("IsScout") is not true &&
            At(f.GetValueOrDefault("Src"), p.X, p.Y) &&
            At(f.GetValueOrDefault("Dst"), p.X + 20f, p.Y);
        // Exact1051 has no Code field. An empty Path means no route to the
        // original selector; this prototype supports only castle1 -> Food2.
        return protocol.Frame("ApiCharMovePathAck", new Dictionary<string, object?>
        {
            ["Path"] = valid ? new[] { (Dictionary<string, object?>)f["Src"]!, (Dictionary<string, object?>)f["Dst"]! }
                : Array.Empty<Dictionary<string, object?>>()
        });
    }

    private byte[] DispatchMarch(VersionedProtocolAdapter.GatewayFrame request)
    {
        var f = request.Fields!;
        // The original DispatchAck callback (WorldMgr.lua 3381) reads Dst before Code.
        byte[] Reject() => protocol.Frame("ApiDispatchTroopAck", new Dictionary<string, object?> { ["Code"] = 2,
            ["Dst"] = f.GetValueOrDefault("Dst") as Dictionary<string, object?> ?? Position(0f, 0f) });
        // Only the inspected local hero/infantry and Food node2 are supported.
        // Reject unsupported intents before reserving any units.
        if (f.GetValueOrDefault("TargetId") is not long target || target != 2 ||
            f.GetValueOrDefault("Offensive") is true || f.GetValueOrDefault("IdleStation") is true ||
            f.GetValueOrDefault("Dst") is not Dictionary<string, object?> dst ||
            f.GetValueOrDefault("Heros") is not List<object?> heroes || heroes.Count != 1 ||
            heroes[0] is not Dictionary<string, object?> hero || hero.GetValueOrDefault("HeroId") is not int heroId ||
            f.GetValueOrDefault("Units") is not List<object?> units || units.Count != 1 ||
            units[0] is not Dictionary<string, object?> unit || unit.GetValueOrDefault("UnitId") is not int unitId ||
            unit.GetValueOrDefault("Count") is not long count || count < 8 || count > int.MaxValue)
            return Reject();
        var p = MapPlacement();
        if (dst.GetValueOrDefault("X") is not float x || !float.IsFinite(x) ||
            dst.GetValueOrDefault("Y") is not float y || !float.IsFinite(y)) return Reject();
        // Native targeted dispatches carry Dst(0,0), unlike the path preview.
        // Resolve only the supported Food2 from this server's own map state.
        if (x == 0f && y == 0f) { x = p.X + 20f; y = p.Y; }
        else if (Math.Abs(x - p.X - 20) > .01f || Math.Abs(y - p.Y) > .01f) return Reject();
        var city = store.LoginNative(NativeNickname);
        var army = store.Army(city.AccountId);
        if (heroId != army.HeroId || unitId != army.UnitId) return Reject();
        var result = store.DispatchWorldMarch(city.AccountId, (int)count, p.X, p.Y);
        if (!result.Success) return Reject();
        var march = result.March!;
        return protocol.Frame("ApiDispatchTroopAck", new Dictionary<string, object?>
            { ["Code"] = SuccessCode, ["Square"] = MarchSquare(march, army), ["Dst"] = dst })
            .Concat(MarchNotifications(march, city, army)).ToArray();
    }

    public (byte[]? Bytes, (long Id, int Phase) State) WorldProgress((long Id, int Phase) previous)
    {
        var owner = store.LoginNative(NativeNickname);
        var march = store.WorldMarch(owner.AccountId);
        if (march is null) return (null, previous);
        var state = (march.Id, march.Phase);
        if (state == previous) return (null, state);
        return (MarchNotifications(march, store.City(owner.AccountId)!, store.Army(owner.AccountId)), state);
    }

    private byte[] MarchNotifications(NativeWorldMarch m, CityState city, NativeArmy army)
    {
        var frames = new List<byte[]>();
        void Add(string api, Dictionary<string, object?> fields) => frames.Add(protocol.Frame(api, fields));
        void Disappear() => Add("ApiCharDisappearNtf", new()
        {
            ["CharId"] = m.Id, ["Tick"] = clock.Tick, ["Dead"] = false, ["DeadAnima"] = false,
            ["SquareBeKilled"] = false, ["PlayerId"] = NativePlayerId,
            ["Pos"] = m.Phase == 4 ? Position(m.StartX, m.StartY) : Position(m.DstX, m.DstY)
        });
        if (m.Phase == 2) Disappear();
        if (m.Phase >= 2) Add("ApiRssUpdateNtf", new() { ["Rss"] = MarchFood(city, m, army), ["Tick"] = clock.Tick });
        if (m.Phase is 1 or 3)
            Add("ApiSquareUpdateNtf", new() { ["Square"] = MarchSquare(m, army), ["Tick"] = clock.Tick });
        if (m.Phase == 4) Disappear();
        Add("ApiPlayerTroopIndexNtf", new() { ["List"] = new[] { MarchIndex(m, army) } });
        if (m.Phase is 1 or 4)
            Add("ApiCastleDetailTroopNtf", CastleUnits(store.Army(city.AccountId)));
        if (m.Phase == 4) Add("ApiResourceNtf", Resources(city));
        return frames.SelectMany(b => b).ToArray();
    }

    private Dictionary<string, object?> MarchSquare(NativeWorldMarch m, NativeArmy army)
    {
        var back = m.Phase == 3;
        var start = back ? Position(m.DstX, m.DstY) : Position(m.StartX, m.StartY);
        var end = back ? Position(m.StartX, m.StartY) : Position(m.DstX, m.DstY);
        var timestamp = back ? m.CollectedMs : m.StartedMs;
        var square = LocalTutorialReplay.PlayerSquare(m.Id, army with { UnitCount = m.Count },
            back ? m.DstX : m.StartX, back ? m.DstY : m.StartY, NativeNickname, NativePlayerId);
        square["CaptainCastlePos"] = Position(m.StartX, m.StartY);
        square["Move"] = new Dictionary<string, object?>
        {
            ["MoveId"] = m.Id * 2 + (back ? 1 : 0), ["Pos"] = start, ["Path"] = new[] { start, end },
            ["Speed"] = back ? m.ReturnSpeed : m.OutboundSpeed, ["PosTs"] = timestamp, ["PathIdx"] = 0, ["StartTs"] = timestamp,
            ["Target"] = new Dictionary<string, object?> { ["CharId"] = back ? NativePlayerId : 2L,
                ["PlayerId"] = back ? NativePlayerId : 0L, ["AllianceId"] = 0L }
        };
        return square;
    }

    private Dictionary<string, object?> MarchTroop(NativeWorldMarch m, NativeArmy army)
    {
        var sq = LocalTutorialReplay.PlayerSquare(m.Id, army with { UnitCount = m.Count }, m.DstX, m.DstY, NativeNickname, NativePlayerId);
        return (Dictionary<string, object?>)((object[])sq["Troops"]!)[0];
    }

    private Dictionary<string, object?> MarchFood(CityState city, NativeWorldMarch? m, NativeArmy army)
    {
        var food = MapFood(city);
        if (m is { Phase: 3 })
        {
            food["Remain"] = Math.Max(0d, Convert.ToDouble(food["Remain"]) - LocalStore.NativeWorldReward);
            food["UpdateTime"] = m.CollectedMs;
        }
        if (m is not { Phase: 2 }) return food;
        food["UpdateTime"] = m.ArrivedMs;
        food["Speed"] = 10d;
        food["Troops"] = new[] { new Dictionary<string, object?>
        {
            ["Troop"] = MarchTroop(m, army), ["StartTime"] = m.ArrivedMs, ["Load"] = 50d,
            ["Speed"] = 10d, ["Collected"] = 0d, ["UpdateTime"] = m.ArrivedMs
        } };
        return food;
    }

    private Dictionary<string, object?> MarchIndex(NativeWorldMarch m, NativeArmy army)
    {
        var index = new Dictionary<string, object?> { ["TroopId"] = m.Id, ["Action"] = m.Phase == 4 ? 2 : 1 };
        if (m.Phase == 4) return index;
        var gather = m.Phase == 2;
        var back = m.Phase == 3;
        var carrierPos = gather || back ? Position(m.DstX, m.DstY) : Position(m.StartX, m.StartY);
        index["Troop"] = MarchTroop(m, army);
        index["State"] = gather ? 6 : 2;
        index["Carrier"] = new Dictionary<string, object?> { ["CharId"] = gather ? 2L : m.Id,
            ["Pos"] = carrierPos, ["CharType"] = gather ? 6 : 1, ["ResType"] = 1 };
        index["Target"] = new Dictionary<string, object?> { ["CharId"] = back ? NativePlayerId : 2L,
            ["Pos"] = back ? Position(m.StartX, m.StartY) : Position(m.DstX, m.DstY),
            ["CharType"] = back ? 3 : 6, ["ResType"] = 1 };
        index["Pos"] = carrierPos;
        index["Load"] = 50d;
        index["Collected"] = back ? 50d : 0d;
        index["CollectStartTime"] = m.ArrivedMs;
        index["CollectSpeed"] = gather ? 10d : 0d;
        index["StartTime"] = back ? m.CollectedMs : gather ? m.ArrivedMs : m.StartedMs;
        index["EndTime"] = back ? m.ReturnedMs : gather ? m.CollectedMs : m.ArrivedMs;
        return index;
    }

    private object[] ActiveSquares(CityState city)
    {
        var m = store.WorldMarch(city.AccountId);
        return m is { Phase: 1 or 3 } ? new object[] { MarchSquare(m, store.Army(city.AccountId)) } : Array.Empty<object>();
    }

    private object[] ActiveTroops(CityState city)
    {
        var m = store.WorldMarch(city.AccountId);
        return m is { Completed: false } ? new object[] { MarchTroop(m, store.Army(city.AccountId)) } : Array.Empty<object>();
    }

    private byte[] ActiveMarchIndexNotification(CityState city, bool onlyIfActive = false)
    {
        var march = store.WorldMarch(city.AccountId);
        if (onlyIfActive && march is not { Completed: false }) return Array.Empty<byte>();
        return protocol.Frame("ApiPlayerTroopIndexNtf", new Dictionary<string, object?>
        { ["List"] = march is { Completed: false } ? new[] { MarchIndex(march, store.Army(city.AccountId)) } : Array.Empty<object>() });
    }
}
