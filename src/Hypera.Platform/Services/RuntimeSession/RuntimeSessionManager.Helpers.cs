using System.Threading.Channels;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    private sealed class DisabledSharpPluginHost : ISharpPluginHost
    {
        public static readonly DisabledSharpPluginHost Instance = new();

        public void Invoke(string methodName, SharpPluginArgument[] arguments) =>
            throw new UnauthorizedAccessException(
                $"CALLSHARP plugin invocation ('{methodName}') is blocked by server security policy.");
    }

    private sealed class TurnYieldDetector : IDisplaySnapshotSink
    {
        public bool RequiresSnapshotMaterialization => false;

        public bool ExplicitYieldEmitted { get; private set; }
        public Action<DisplayFrameNotification>? FrameCallback { get; set; }

        public void ResetTurnFlags() => ExplicitYieldEmitted = false;

        public void OnFrameReady(DisplayFrameNotification notification)
        {
            if (notification.Reason is DisplayFrameReason.Await or DisplayFrameReason.Yield &&
                notification.EngineStatus == EngineStepStatus.Yielded)
            {
                ExplicitYieldEmitted = true;
            }

            FrameCallback?.Invoke(notification);
        }
    }

    private sealed class SessionFrameSubscription : ISessionFrameSubscription
    {
        private readonly ManagedSession _session;
        private readonly Channel<SessionFrameSignal> _channel;
        private int _disposed;

        public SessionFrameSubscription(
            ManagedSession session,
            Guid sessionId,
            Channel<SessionFrameSignal> channel,
            bool requireExplicitAck)
        {
            _session = session;
            SessionId = sessionId;
            _channel = channel;
            RequireExplicitAck = requireExplicitAck;
        }

        public Guid SessionId { get; }
        public bool RequireExplicitAck { get; }
        public ChannelReader<SessionFrameSignal> Frames => _channel.Reader;

        public void TryPublish(SessionFrameSignal signal) => _channel.Writer.TryWrite(signal);

        public void Complete() => _channel.Writer.TryComplete();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _channel.Writer.TryComplete();
                _session.RemoveFrameSubscription(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
