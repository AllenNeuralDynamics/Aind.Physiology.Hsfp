using System;
using System.Reactive.Linq;
using System.Windows.Forms;
using AindPhysiologyHsfp;
using Bonsai;

[Combinator]
public class ValidateHsfpRigTiming
{
    public IObservable<AindPhysioHsfpRig> Process(IObservable<AindPhysioHsfpRig> source)
    {
        return Check(source, message => MessageBox.Show(message, "HSFP rig timing",
            MessageBoxButtons.OK, MessageBoxIcon.Error));
    }

    internal static IObservable<AindPhysioHsfpRig> Check(IObservable<AindPhysioHsfpRig> source, Action<string> report)
    {
        return source.Do(rig =>
        {
            try { HsfpTriggerSchedule.Validate(rig); }
            catch (ArgumentException error)
            {
                Console.Error.WriteLine(error.Message);
                report(error.Message);
                throw;
            }
        });
    }
}
