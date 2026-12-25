using Asv.Mavlink.Common;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using GroundCon.GStreamer;
using GroundCon.Views;
using LockPilot.Shared;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Screen = Caliburn.Micro.Screen;

namespace GroundCon.ViewModels;

sealed class MainViewModel : Screen, IDisposable
{
    readonly AppSettings m_Settings;
    readonly CommandClient m_CommandClient;
    readonly OverlayReader m_OverlayReader;
    readonly GstRtpReceiver m_RtpReceiver;
    readonly MavlinkPilot m_MavlinkPilot;
    readonly DispatcherTimer m_StatusTextTimer;
    readonly Task m_OverlayTask;
    readonly Task m_RtpTask;

    public MainViewModel()
    {
        m_Settings = AppSettings.Load(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        m_CommandClient = new(m_Settings.LockPilot.Host, m_Settings.LockPilot.CommandPort);
        m_OverlayReader = new(m_Settings.OverlayPort);
        m_RtpReceiver = GstRtpReceiver.Open(m_Settings.RtpPort);
        if (!m_RtpReceiver.IsOpened)
        {
            m_CommandClient.Dispose();
            m_OverlayReader.Dispose();
            m_RtpReceiver.Dispose();
            m_ReceiveToken.Dispose();
            throw new InvalidOperationException($"Cannot open RTP receiver: {m_RtpReceiver.Error}");
        }
        m_MavlinkPilot = new(m_Settings);
        m_MavlinkPilot.IsArmedChanged += MavlinkPilot_IsArmedChanged;
        m_MavlinkPilot.StatusChanged += MavlinkPilot_StatusChanged;
        m_MavlinkPilot.PositionChanged += MavlinkPilot_PositionChanged;
        m_MavlinkPilot.VfrHudChanged += MavlinkPilot_VfrHudChanged;
        m_MavlinkPilot.AngleOfAttackChanged += MavlinkPilot_AngleOfAttackChanged;
        m_MavlinkPilot.SticksChanged += MavlinkPilot_SticksChanged;
        m_MavlinkPilot.StatusTextReceived += MavlinkPilot_StatusTextReceived;

        m_StatusTextTimer = new() { Interval = TimeSpan.FromMilliseconds(m_Settings.StatusTextDisplayMs) };
        m_StatusTextTimer.Tick += StatusTextTimer_Tick;

        m_OverlayTask = Task.Run(ReceiveOverlay);
        m_RtpTask = Task.Run(ReceiveRtp);
    }

    bool m_Disposed;

    public void Dispose()
    {
        if (m_Disposed)
        {
            return;
        }

        m_ReceiveToken.Cancel();
        try
        {
            Task.WaitAll(m_OverlayTask, m_RtpTask);
        }
        catch (AggregateException)
        {
        }

        m_CommandClient.Dispose();
        m_OverlayReader.Dispose();
        m_RtpReceiver.Dispose();
        m_ReceiveToken.Dispose();
        m_MavlinkPilot.IsArmedChanged -= MavlinkPilot_IsArmedChanged;
        m_MavlinkPilot.StatusChanged -= MavlinkPilot_StatusChanged;
        m_MavlinkPilot.PositionChanged -= MavlinkPilot_PositionChanged;
        m_MavlinkPilot.VfrHudChanged -= MavlinkPilot_VfrHudChanged;
        m_MavlinkPilot.AngleOfAttackChanged -= MavlinkPilot_AngleOfAttackChanged;
        m_MavlinkPilot.SticksChanged -= MavlinkPilot_SticksChanged;
        m_MavlinkPilot.StatusTextReceived -= MavlinkPilot_StatusTextReceived;
        m_MavlinkPilot.Dispose();

        m_StatusTextTimer.Stop();
        m_StatusTextTimer.Tick -= StatusTextTimer_Tick;

        m_Disposed = true;
    }

    public int AimWidth => m_Settings.AimWidth;

    public int AimHeight => m_Settings.AimHeight;

    public double AimLeft => (FrameWidth - AimWidth) / 2.0;

    public double AimTop => (FrameHeight - AimHeight) / 2.0 + FlightAngles.VelocityVectorOffsetY(m_MavlinkPilot.AngleOfAttack, m_Settings.VerticalFov, FrameHeight);

    int m_FrameWidth;

    public int FrameWidth
    {
        get => m_FrameWidth;
        private set
        {
            if (Set(ref m_FrameWidth, value))
            {
                NotifyOfPropertyChange(nameof(AimLeft));
                RecalcFit();
            }
        }
    }

    int m_FrameHeight;

    public int FrameHeight
    {
        get => m_FrameHeight;
        private set
        {
            if (Set(ref m_FrameHeight, value))
            {
                NotifyOfPropertyChange(nameof(AimTop));
                RecalcFit();
            }
        }
    }

    TargetTrackerState m_TrackerState;

    public TargetTrackerState TrackerState
    {
        get => m_TrackerState;
        private set
        {
            if (Set(ref m_TrackerState, value))
            {
                NotifyOfPropertyChange(nameof(IsTracking));
                NotifyOfPropertyChange(nameof(TrackerStateBrush));
            }
        }
    }

    public bool IsTracking => TrackerState == TargetTrackerState.Tracking;

    public IBrush TrackerStateBrush => TrackerState switch
    {
        TargetTrackerState.Tracking => Brushes.Lime,
        TargetTrackerState.Lost => Brushes.Red,
        _ => Brushes.LightGray
    };

    OverlayRect m_OverlayRect;

    public OverlayRect OverlayRect
    {
        get => m_OverlayRect;
        private set => Set(ref m_OverlayRect, value);
    }

    string m_TargetLabel;

    public string TargetLabel
    {
        get => m_TargetLabel;
        private set
        {
            if (Set(ref m_TargetLabel, value))
            {
                NotifyOfPropertyChange(nameof(HasTargetLabel));
            }
        }
    }

    public bool HasTargetLabel => TargetLabel != null;

    string m_FpsLabel;

    public string FpsLabel
    {
        get => m_FpsLabel;
        private set => Set(ref m_FpsLabel, value);
    }

    public string MavlinkStatus => $"MAVLink: {m_MavlinkPilot.Status}";

    public async Task PitchUp() => await m_MavlinkPilot.Pitch(1);

    public async Task PitchDown() => await m_MavlinkPilot.Pitch(-1);

    public async Task YawLeft() => await m_MavlinkPilot.Yaw(-1);

    public async Task YawRight() => await m_MavlinkPilot.Yaw(1);

    public async Task ThrottleUp() => await m_MavlinkPilot.Throttle(1);

    public async Task ThrottleDown() => await m_MavlinkPilot.Throttle(-1);

    public async Task ReleaseRcOverride() => await m_MavlinkPilot.ReleaseRcOverride();

    public async Task ToggleArm() => await m_MavlinkPilot.ToggleArm();

    public string ToggleArmLabel => m_MavlinkPilot.IsArmed ? "Disarm" : "Arm";

    private void MavlinkPilot_IsArmedChanged() => Dispatcher.UIThread.Post(() => NotifyOfPropertyChange(nameof(ToggleArmLabel)));

    private void MavlinkPilot_StatusChanged() => Dispatcher.UIThread.Post(() => NotifyOfPropertyChange(nameof(MavlinkStatus)));

    public string AltitudeLabel => $"Alt: {m_MavlinkPilot.Altitude?.ToString("F1") ?? "—"} m";

    private void MavlinkPilot_PositionChanged() => Dispatcher.UIThread.Post(() => NotifyOfPropertyChange(nameof(AltitudeLabel)));

    public string AirSpeedLabel => $"AS: {m_MavlinkPilot.AirSpeed?.ToString("F1") ?? "—"} m/s";

    public string GroundSpeedLabel => $"GS: {m_MavlinkPilot.GroundSpeed?.ToString("F1") ?? "—"} m/s";

    public string VerticalSpeedLabel => $"VS: {m_MavlinkPilot.VerticalSpeed?.ToString("+0.0;-0.0;0.0") ?? "—"} m/s";

    public string ThrottleLabel => $"Thr: {m_MavlinkPilot.ThrottlePercent?.ToString() ?? "—"}%";

    private void MavlinkPilot_VfrHudChanged() => Dispatcher.UIThread.Post(() =>
    {
        NotifyOfPropertyChange(nameof(AirSpeedLabel));
        NotifyOfPropertyChange(nameof(GroundSpeedLabel));
        NotifyOfPropertyChange(nameof(VerticalSpeedLabel));
        NotifyOfPropertyChange(nameof(ThrottleLabel));
    });

    public string AngleOfAttackLabel => $"AoA: {m_MavlinkPilot.AngleOfAttack?.ToString("F1") ?? "—"}°";

    private void MavlinkPilot_AngleOfAttackChanged() => Dispatcher.UIThread.Post(() =>
    {
        NotifyOfPropertyChange(nameof(AngleOfAttackLabel));
        NotifyOfPropertyChange(nameof(AimTop));
    });

    public string PitchStickLabel => $"🕹Pit: {m_MavlinkPilot.PitchOffset?.ToString("+0;-0;0") ?? "—"}";

    public string YawStickLabel => $"🕹Yaw: {m_MavlinkPilot.YawOffset?.ToString("+0;-0;0") ?? "—"}";

    public string ThrottleStickLabel => $"🕹Thr: {m_MavlinkPilot.ThrottleOffset?.ToString("+0;-0;0") ?? "—"}";

    private void MavlinkPilot_SticksChanged() => Dispatcher.UIThread.Post(() =>
    {
        NotifyOfPropertyChange(nameof(PitchStickLabel));
        NotifyOfPropertyChange(nameof(YawStickLabel));
        NotifyOfPropertyChange(nameof(ThrottleStickLabel));
    });

    string m_StatusText;

    public string StatusText
    {
        get => m_StatusText;
        private set
        {
            if (Set(ref m_StatusText, value))
            {
                NotifyOfPropertyChange(nameof(HasStatusText));
            }
        }
    }

    public bool HasStatusText => StatusText != null;

    IBrush m_StatusTextBrush = Brushes.LightGray;

    public IBrush StatusTextBrush
    {
        get => m_StatusTextBrush;
        private set => Set(ref m_StatusTextBrush, value);
    }

    private void MavlinkPilot_StatusTextReceived(string text, MavSeverity severity) => Dispatcher.UIThread.Post(() =>
    {
        StatusText = text;
        StatusTextBrush = severity switch
        {
            <= MavSeverity.MavSeverityError => Brushes.Red,
            MavSeverity.MavSeverityWarning => Brushes.Yellow,
            _ => Brushes.LightGray
        };

        m_StatusTextTimer.Stop();
        m_StatusTextTimer.Start();
    });

    private void StatusTextTimer_Tick(object sender, EventArgs e)
    {
        StatusText = null;

        m_StatusTextTimer.Stop();
    }

    string m_YoloElapsedLabel;

    public string YoloElapsedLabel
    {
        get => m_YoloElapsedLabel;
        private set
        {
            if (Set(ref m_YoloElapsedLabel, value))
            {
                NotifyOfPropertyChange(nameof(HasYoloElapsedLabel));
            }
        }
    }

    public bool HasYoloElapsedLabel => YoloElapsedLabel != null;

    Size m_VideoSize;

    public void OnVideoSizeChanged(Size size)
    {
        m_VideoSize = size;
        RecalcFit();
    }

    private void RecalcFit()
    {
        if (FrameWidth > 0 && FrameHeight > 0 && m_VideoSize.Width > 0 && m_VideoSize.Height > 0)
        {
            FitScale = Math.Min(m_VideoSize.Width / FrameWidth, m_VideoSize.Height / FrameHeight);
        }
    }

    double m_FitScale = 1;

    public double FitScale
    {
        get => m_FitScale;
        private set
        {
            if (Set(ref m_FitScale, value))
            {
                NotifyOfPropertyChange(nameof(OverlayStrokeThickness));
            }
        }
    }

    public double OverlayStrokeThickness => 2 / FitScale;

    public void Capture()
    {
        SendCaptureSetup();
        Send(Command.Capture);
    }

    public void Reset() => Send(Command.Reset);

    public async Task Quit()
    {
        Send(Command.Quit);

        await TryCloseAsync();
    }

    private void SendCaptureSetup() => m_CommandClient.Send(new CaptureSetupMessage
    {
        AimX = (int)Math.Round(AimLeft),
        AimY = (int)Math.Round(AimTop),
        AimWidth = AimWidth,
        AimHeight = AimHeight
    });

    private void Send(Command command) => m_CommandClient.Send(new CommandMessage { Command = command });

    IMainView m_View;

    protected override void OnViewLoaded(object view) => m_View = view as IMainView;

    protected override Task OnDeactivateAsync(bool close, CancellationToken cancellationToken)
    {
        if (close)
        {
            Dispose();
        }
        return Task.CompletedTask;
    }

    readonly CancellationTokenSource m_ReceiveToken = new();

    private async Task ReceiveOverlay()
    {
        while (!m_ReceiveToken.IsCancellationRequested)
        {
            try
            {
                var message = await m_OverlayReader.Read(m_ReceiveToken.Token);
                Dispatcher.UIThread.Post(() =>
                {
                    TrackerState = message.State;
                    OverlayRect = message.Rect;
                    TargetLabel = message.ClassName != null ? $"{message.ClassName} {message.Confidence:p0}" : null;
                    YoloElapsedLabel = message.YoloElapsedMilliseconds != null ? $"Reloc: {message.YoloElapsedMilliseconds} ms" : null;
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    FrameBuffer m_Frame;
    readonly Lock m_FrameLock = new();
    bool m_FramePosted;

    private void ReceiveRtp()
    {
        FrameBuffer frame = null;
        while (!m_ReceiveToken.IsCancellationRequested)
        {
            if (m_RtpReceiver.Read(ref frame))
            {
                var byteCount = frame.Width * frame.Height * 4;
                lock (m_FrameLock)
                {
                    if (m_Frame == null || m_Frame.Data.Length != byteCount)
                    {
                        m_Frame = new(new byte[byteCount], frame.Width, frame.Height);
                    }
                    Buffer.BlockCopy(frame.Data, 0, m_Frame.Data, 0, byteCount);
                    if (!m_FramePosted)
                    {
                        Dispatcher.UIThread.Post(ApplyFrame, DispatcherPriority.Render);
                        m_FramePosted = true;
                    }
                }
            }
        }
    }

    int m_FpsFrameCount;
    readonly Stopwatch m_FpsWatch = Stopwatch.StartNew();

    private void ApplyFrame()
    {
        lock (m_FrameLock)
        {
            if (FrameBitmap == null || FrameBitmap.PixelSize.Width != m_Frame.Width || FrameBitmap.PixelSize.Height != m_Frame.Height)
            {
                FrameBitmap = new(new(m_Frame.Width, m_Frame.Height), new(96, 96), PixelFormats.Bgra8888);
                FrameWidth = m_Frame.Width;
                FrameHeight = m_Frame.Height;
            }

            using (var lockedBuffer = FrameBitmap.Lock())
            {
                var rowBytes = m_Frame.Width * 4;
                if (rowBytes == lockedBuffer.RowBytes)
                {
                    Marshal.Copy(m_Frame.Data, 0, lockedBuffer.Address, rowBytes * m_Frame.Height);
                }
                else
                {
                    for (var y = 0; y < m_Frame.Height; ++y)
                    {
                        Marshal.Copy(m_Frame.Data, y * rowBytes, lockedBuffer.Address + y * lockedBuffer.RowBytes, rowBytes);
                    }
                }
            }
            m_FramePosted = false;
        }

        m_FpsFrameCount++;
        var elapsedSeconds = m_FpsWatch.Elapsed.TotalSeconds;
        if (elapsedSeconds >= 1)
        {
            FpsLabel = $"FPS: {m_FpsFrameCount / elapsedSeconds:0}";
            m_FpsFrameCount = 0;
            m_FpsWatch.Restart();
        }

        m_View?.InvalidateVideo();
    }

    WriteableBitmap m_FrameBitmap;

    public WriteableBitmap FrameBitmap
    {
        get => m_FrameBitmap;
        private set => Set(ref m_FrameBitmap, value);
    }
}
