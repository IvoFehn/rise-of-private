// Own rule local-fte-v1 (docs/local-rules/fte.md). Installed by the host only when the
// "fte" section of ROK_LOCAL_GAME_RULES enables the played intro; null keeps the previous behaviour.
public static class LocalFteHooks
{
    // ApiFteStepReq(20) telemetry: character, step, step key, tutorial version. The
    // original client sends it without callback; recording never changes the reply.
    public static Action<long,int,string,string>? RecordStep { get; set; }
    // Tutorial config name for ApiFteVersionNtf (TutorialMgr_FTE.HandleFteVersionNtf uses V)
    // while the character's FTE_STATE is unfinished; null = no notification.
    public static Func<long,string?>? TutorialVersion { get; set; }
    // Intro fog bitmap (ApiFogInfoNewNtf.Unlocked) for character at city x,y; null = unchanged.
    public static Func<long,float,float,byte[]?>? Fog { get; set; }
}
