using Asv.Common;
using Asv.IO;
using Asv.Mavlink;
using Asv.Mavlink.Common;
using Asv.Mavlink.Minimal;
using R3;

namespace GroundCon;

sealed class MavlinkPilot : IDisposable
{
    readonly AppSettings.MavlinkSettings m_Settings;
    readonly IProtocolRouter m_Router;
    readonly PacketSequenceCalculator m_Sequence = new();

    public MavlinkPilot(AppSettings settings)
    {
        m_Settings = settings.Mavlink;
        Status = $"waiting on UDP {m_Settings.Port}";

        var messageFactory = MavlinkV2Protocol.CreateMessageFactory();
        var protocol = Protocol.Create(builder =>
        {
            builder.PortTypes.RegisterUdpPort();
            builder.RegisterMavlinkV2Protocol(messageFactory);
        });
        m_Router = protocol.CreateRouter("GroundCon");
        m_Router.AddUdpPort(port =>
        {
            port.Host = "0.0.0.0";
            port.Port = m_Settings.Port;
            port.ReadEmptyLoopDelayMs = 1;
        });

        var context = new CoreServices(m_Sequence, m_Router, protocol, messageFactory);
        var identity = new MavlinkIdentity(m_Settings.SystemId, m_Settings.ComponentId);
        StartGcs(identity, context);

        FindVehicle(identity, context);
        RepeatRcOverridePeriodically();
    }

    IServerDevice m_Gcs;

    private void StartGcs(MavlinkIdentity identity, CoreServices context)
    {
        m_Gcs = ServerDevice.Create(identity, context, builder =>
        {
            builder.RegisterHeartbeat(new() { HeartbeatRateMs = m_Settings.SendPeriodMs });
        });
        var heartbeat = m_Gcs.GetHeartbeat();
        heartbeat.Set(heartbeat =>
        {
            heartbeat.Type = MavType.MavTypeGcs;
            heartbeat.Autopilot = MavAutopilot.MavAutopilotInvalid;
        });
        m_Gcs.Start();
    }

    HeartbeatClient m_Vehicle;
    readonly CompositeDisposable m_Subscriptions = [];

    private void FindVehicle(MavlinkIdentity identity, CoreServices context)
    {
        m_Router.OnRxMessage
            .OfType<IProtocolMessage, HeartbeatPacket>()
            .Where(packet => packet.Payload.Autopilot != MavAutopilot.MavAutopilotInvalid)
            .Take(1)
            .Subscribe(packet =>
            {
                var clientIdentity = new MavlinkClientIdentity(identity, packet.FullId);
                m_Vehicle = new(clientIdentity, new(), context);
                OnVehicleFound();
            })
            .AddTo(m_Subscriptions);
    }

    private void OnVehicleFound()
    {
        m_Vehicle.Link.State
            .CombineLatest(m_Vehicle.RawHeartbeat, (link, heartbeat) => FormatStatus(link, heartbeat))
            .DistinctUntilChanged()
            .Subscribe(status =>
            {
                Status = status;
                StatusChanged?.Invoke();
            })
            .AddTo(m_Subscriptions);

        m_Vehicle.Link.State
            .Where(link => link == LinkState.Connected)
            .SubscribeAwait(async (_, _) =>
            {
                await SetStabilizeMode();
                await RequestTelemetry();
            })
            .AddTo(m_Subscriptions);

        m_Vehicle.RawHeartbeat
            .Where(heartbeat => heartbeat != null)
            .Select(heartbeat => heartbeat.BaseMode.HasFlag(MavModeFlag.MavModeFlagSafetyArmed))
            .DistinctUntilChanged()
            .Subscribe(armed =>
            {
                IsArmed = armed;
                IsArmedChanged?.Invoke();
            })
            .AddTo(m_Subscriptions);

        var positions = VehiclePackets<LocalPositionNedPacket>().Select(packet => packet.Payload);
        positions
            .Subscribe(position =>
            {
                Altitude = -position.Z;
                PositionChanged?.Invoke();
            })
            .AddTo(m_Subscriptions);

        var huds = VehiclePackets<VfrHudPacket>().Select(packet => packet.Payload);
        huds
            .Subscribe(hud =>
            {
                AirSpeed = hud.Airspeed;
                GroundSpeed = hud.Groundspeed;
                VerticalSpeed = hud.Climb;
                ThrottlePercent = hud.Throttle;
                VfrHudChanged?.Invoke();
            })
            .AddTo(m_Subscriptions);

        var attitudes = VehiclePackets<AttitudeQuaternionPacket>().Select(packet => packet.Payload);
        attitudes
            .CombineLatest(positions, (attitude, position) => FlightAngles.AngleOfAttack(attitude.Q1, attitude.Q2, attitude.Q3, attitude.Q4, position.Vx, position.Vy, position.Vz,
                m_Settings.MinAngleOfAttackSpeed))
            .Subscribe(angle =>
            {
                AngleOfAttack = angle;
                AngleOfAttackChanged?.Invoke();
            })
            .AddTo(m_Subscriptions);

        var statusTexts = VehiclePackets<StatustextPacket>().Select(packet => packet.Payload);
        statusTexts
            .Subscribe(statusText =>
            {
                var text = new string(statusText.Text);
                text = text.TrimEnd('\0');
                StatusTextReceived?.Invoke(text, statusText.Severity);
            })
            .AddTo(m_Subscriptions);
    }

    public event Action<string, MavSeverity> StatusTextReceived;

    private Observable<T> VehiclePackets<T>() where T : MavlinkMessage => m_Router.OnRxMessage
        .OfType<IProtocolMessage, T>()
        .Where(packet => packet.SystemId == m_Vehicle.Identity.Target.SystemId && packet.ComponentId == m_Vehicle.Identity.Target.ComponentId);

    private async Task SetStabilizeMode() => await SendCommand(MavCmd.MavCmdDoSetMode, (float)MavModeFlag.MavModeFlagCustomModeEnabled, 0);

    bool m_TelemetryRequested;

    private async Task RequestTelemetry()
    {
        var periodMks = m_Settings.TelemetryPeriodMs * 1000;
        await RequestMessageInterval(AttitudeQuaternionPacket.MessageId, periodMks);
        await RequestMessageInterval(LocalPositionNedPacket.MessageId, periodMks);
        await RequestMessageInterval(VfrHudPacket.MessageId, periodMks);
        m_TelemetryRequested = true;
    }

    private async Task ResetTelemetry()
    {
        await RequestMessageInterval(AttitudeQuaternionPacket.MessageId, 0);
        await RequestMessageInterval(LocalPositionNedPacket.MessageId, 0);
        await RequestMessageInterval(VfrHudPacket.MessageId, 0);
    }

    private async Task RequestMessageInterval(int messageId, int periodMks) => await SendCommand(MavCmd.MavCmdSetMessageInterval, messageId, periodMks);

    public bool IsArmed { get; private set; }

    public event Action IsArmedChanged;

    public async Task ToggleArm()
    {
        if (m_Vehicle != null)
        {
            await SendCommand(MavCmd.MavCmdComponentArmDisarm, !IsArmed ? 1 : 0);
        }
    }

    private async Task SendCommand(MavCmd command, float param1 = 0, float param2 = 0)
    {
        var packet = new CommandLongPacket
        {
            SystemId = m_Settings.SystemId,
            ComponentId = m_Settings.ComponentId,
            Sequence = m_Sequence.GetNextSequenceNumber(),
            Payload =
            {
                TargetSystem = m_Vehicle.Identity.Target.SystemId,
                TargetComponent = m_Vehicle.Identity.Target.ComponentId,
                Command = command,
                Param1 = param1,
                Param2 = param2
            }
        };
        await m_Router.Send(packet);
    }

    public double? Altitude { get; private set; }

    public event Action PositionChanged;

    public double? AirSpeed { get; private set; }

    public double? GroundSpeed { get; private set; }

    public double? VerticalSpeed { get; private set; }

    public int? ThrottlePercent { get; private set; }

    public event Action VfrHudChanged;

    public double? AngleOfAttack { get; private set; }

    public event Action AngleOfAttackChanged;

    private string FormatStatus(LinkState link, HeartbeatPayload heartbeat)
    {
        var name = $"sys {m_Vehicle.Identity.Target.SystemId}";
        if (heartbeat == null)
        {
            return $"{name} connecting";
        }
        if (link == LinkState.Disconnected)
        {
            return $"{name} disconnected";
        }
        var armed = heartbeat.BaseMode.HasFlag(MavModeFlag.MavModeFlagSafetyArmed);
        return $"{name} {(armed ? "armed" : "disarmed")}";
    }

    private void RepeatRcOverridePeriodically()
    {
        Observable.Interval(TimeSpan.FromMilliseconds(m_Settings.SendPeriodMs))
            .SubscribeAwait(async (_, _) => await RepeatRcOverride())
            .AddTo(m_Subscriptions);
    }

    public string Status { get; private set; }

    public event Action StatusChanged;

    public async Task Pitch(int direction)
    {
        using (await m_Lock.LockAsync())
        {
            IncrementValue(ref m_Pitch, direction, m_Settings.PitchStep, m_Settings.MaxPitchChange);
            await EngageSticks();
        }
    }

    public async Task Yaw(int direction)
    {
        using (await m_Lock.LockAsync())
        {
            IncrementValue(ref m_Yaw, direction, m_Settings.YawStep, m_Settings.MaxYawChange);
            await EngageSticks();
        }
    }

    public async Task Throttle(int direction)
    {
        using (await m_Lock.LockAsync())
        {
            IncrementValue(ref m_Throttle, direction, m_Settings.ThrottleStep, m_Settings.MaxThrottleChange);
            await EngageSticks();
        }
    }

    private static void IncrementValue(ref int value, int direction, int step, int max) => value = Math.Clamp(value + Math.Sign(direction) * step, -max, max);

    readonly AsyncLock m_Lock = new();
    int m_Pitch;
    int m_Yaw;
    int m_Throttle;
    bool m_RcOverriding;

    public int? PitchOffset => m_RcOverriding ? m_Pitch : null;

    public int? YawOffset => m_RcOverriding ? m_Yaw : null;

    public int? ThrottleOffset => m_RcOverriding ? m_Throttle : null;

    public async Task ReleaseRcOverride()
    {
        using (await m_Lock.LockAsync())
        {
            m_Pitch = 0;
            m_Yaw = 0;
            m_Throttle = 0;
            m_RcOverriding = false;
            await SendRcOverride(0, 0, 0);
        }
        SticksChanged?.Invoke();
    }

    private async Task EngageSticks()
    {
        m_RcOverriding = true;
        await SendSticks();
        SticksChanged?.Invoke();
    }

    public event Action SticksChanged;

    private async Task RepeatRcOverride()
    {
        using (await m_Lock.LockAsync())
        {
            if (m_RcOverriding)
            {
                await SendSticks();
            }
        }
    }

    private async Task SendSticks() => await SendRcOverride((ushort)(1500 + m_Pitch), (ushort)(1500 + m_Yaw), (ushort)(1500 + m_Throttle));

    private async Task SendRcOverride(ushort pitchPwm, ushort yawPwm, ushort throttlePwm)
    {
        if (m_Vehicle == null)
        {
            return;
        }

        var packet = new RcChannelsOverridePacket
        {
            SystemId = m_Settings.SystemId,
            ComponentId = m_Settings.ComponentId,
            Sequence = m_Sequence.GetNextSequenceNumber(),
            Payload =
            {
                TargetSystem = m_Vehicle.Identity.Target.SystemId,
                TargetComponent = m_Vehicle.Identity.Target.ComponentId,
                Chan1Raw = ushort.MaxValue,
                Chan2Raw = pitchPwm,
                Chan3Raw = throttlePwm,
                Chan4Raw = yawPwm,
                Chan5Raw = ushort.MaxValue,
                Chan6Raw = ushort.MaxValue,
                Chan7Raw = ushort.MaxValue,
                Chan8Raw = ushort.MaxValue
            }
        };
        await m_Router.Send(packet);
    }

    public void Dispose()
    {
        m_Subscriptions.Dispose();
        m_Gcs.Dispose();
        if (m_RcOverriding && m_Vehicle != null)
        {
            var releasedTask = m_Router.Ports[0].OnTxMessage
                .OfType<IProtocolMessage, RcChannelsOverridePacket>()
                .Where(packet => packet.Payload.Chan2Raw == 0)
                .FirstAsync();
            _ = ReleaseRcOverride();
            releasedTask.Wait(TimeSpan.FromSeconds(1));
        }
        if (m_TelemetryRequested && m_Vehicle != null)
        {
            var resetTask = m_Router.Ports[0].OnTxMessage
                .OfType<IProtocolMessage, CommandLongPacket>()
                .Where(packet => packet.Payload.Command == MavCmd.MavCmdSetMessageInterval && packet.Payload.Param1 == LocalPositionNedPacket.MessageId && packet.Payload.Param2 == 0)
                .FirstAsync();
            _ = ResetTelemetry();
            resetTask.Wait(TimeSpan.FromSeconds(1));
        }
        m_Vehicle?.Dispose();
        m_Router.Dispose();
    }
}
