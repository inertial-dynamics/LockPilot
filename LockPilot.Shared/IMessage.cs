using MessagePack;

namespace LockPilot.Shared;

[MessagePackObject]
[UnionTag<CommandMessage>(0)]
[UnionTag<CaptureSetupMessage>(1)]
public interface IMessage
{
    public static byte[] Serialize(IMessage command) => MessagePackSerializer.Serialize(command);

    public static IMessage Deserialize(byte[] bytes) => MessagePackSerializer.Deserialize<IMessage>(bytes);
}
