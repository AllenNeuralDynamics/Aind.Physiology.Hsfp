using System;
using System.Reactive.Linq;
using Bonsai;
using Bonsai.Harp;

[Combinator]
public class OpenHsfpCuttlefish
{
    public IObservable<HarpMessage> Process(IObservable<HarpMessage> commands, IObservable<string> ports)
    {
        return Connect(ports, port => new AllenNeuralDynamics.Cuttlefish.Device
        {
            PortName = port,
            OperationMode = OperationMode.Active,
            OperationLed = LedState.On,
            DumpRegisters = true,
            VisualIndicators = LedState.On,
            Heartbeat = EnableFlag.Enabled,
            IgnoreErrors = true
        }.Generate(commands).Do(ReportPwmStatus));
    }

    static void ReportPwmStatus(HarpMessage message)
    {
        if (message.Error)
        {
            Console.Error.WriteLine("HSFP cuTTLefish error reply: {0}", message);
            return;
        }
        if (message.Address == AllenNeuralDynamics.Cuttlefish.ScheduleStatus.Address &&
            message.MessageType == MessageType.Event)
        {
            var status = AllenNeuralDynamics.Cuttlefish.ScheduleStatus.GetTimestampedPayload(message);
            Console.WriteLine("HSFP cuTTLefish ScheduleStatus={0} at Harp {1:R} s{2}",
                status.Value, status.Seconds, status.Value == 1 ? " (missed deadline; PWM schedule aborted)" : "");
        }
        else if (message.Address == AllenNeuralDynamics.Cuttlefish.PwmState.Address &&
            (message.MessageType == MessageType.Event || message.MessageType == MessageType.Write))
        {
            Console.WriteLine("HSFP cuTTLefish PWM {0}: {1} ({2})", message.MessageType,
                AllenNeuralDynamics.Cuttlefish.PwmState.GetPayload(message), message);
        }
    }

    internal static IObservable<HarpMessage> Connect(IObservable<string> ports,
        Func<string, IObservable<HarpMessage>> open)
    {
        return ports.FirstAsync().SelectMany(port =>
        {
            if (string.IsNullOrWhiteSpace(port))
                throw new InvalidOperationException("The rig must specify cuttlefish.port_name.");
            return Observable.Defer(() => open(port)).Catch<HarpMessage, Exception>(error =>
                Observable.Throw<HarpMessage>(new InvalidOperationException(string.Format(
                    "cuTTLefish on {0}: {1} ({2}, HRESULT 0x{3:X8})",
                    port, error.Message, error.GetType().Name, error.HResult), error)));
        });
    }
}
