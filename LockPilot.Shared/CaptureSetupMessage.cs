using MessagePack;

namespace LockPilot.Shared;

[MessagePackObject]
public class CaptureSetupMessage : IMessage
{
    [Key(0)]
    public int AimX { get; init; }

    [Key(1)]
    public int AimY { get; init; }

    [Key(2)]
    public int AimWidth { get; init; }

    [Key(3)]
    public int AimHeight { get; init; }
}
