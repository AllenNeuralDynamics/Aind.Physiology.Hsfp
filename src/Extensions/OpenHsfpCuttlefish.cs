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
        }.Generate(commands));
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
