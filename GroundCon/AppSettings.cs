using System.Text.Json;

namespace GroundCon;

class AppSettings
{
    public required int AimWidth { get; init; }

    public required int AimHeight { get; init; }

    public required double VerticalFov { get; init; }

    public required int OverlayPort { get; init; }

    public required int RtpPort { get; init; }

    public required int StatusTextDisplayMs { get; init; }

    public required LockPilotSettings LockPilot { get; init; }

    public required MavlinkSettings Mavlink { get; init; }

    public static AppSettings Load(string path) => JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));

    public class LockPilotSettings
    {
        public required string Host { get; init; }

        public required int CommandPort { get; init; }
    }

    public class MavlinkSettings
    {
        public required int Port { get; init; }

        public required byte SystemId { get; init; }

        public required byte ComponentId { get; init; }

        public required int MaxPitchChange { get; init; }

        public required int PitchStep { get; init; }

        public required int MaxYawChange { get; init; }

        public required int YawStep { get; init; }

        public required int MaxThrottleChange { get; init; }

        public required int ThrottleStep { get; init; }

        public required int SendPeriodMs { get; init; }

        public required int TelemetryPeriodMs { get; init; }

        public required float MinAngleOfAttackSpeed { get; init; }
    }
}
