using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

sealed class FanLease : IDisposable
{
    readonly IFanHardware hardware;
    readonly int[] fans;
    readonly List<int> owned=new List<int>();
    readonly FanPreview regulator=new FanPreview();
    FanCurve graph;
    int previous=-1;

    internal FanLease(IFanHardware hardware,int fan)
    {
        this.hardware=hardware;
        if (fan< -1 || fan>=hardware.Count || hardware.Count<1 || hardware.Count>16 ||
            hardware.Minimum<0 || hardware.Maximum>100 || hardware.Minimum>hardware.Maximum)
            throw new ArgumentOutOfRangeException("fan");
        fans=fan<0 ? Enumerable.Range(0,hardware.Count).ToArray() : new[]{fan};
        foreach (int slot in fans)
            if (!hardware.Automatic(slot))
                throw new InvalidOperationException("Вентилятор "+(slot+1)+" уже в ручном режиме. Верните штатную автоматику в другой программе.");
    }

    internal int Apply(FanCurve curve,double? targetTemperature,int delay,int hysteresis,long now)
    {
        if (delay<0 || delay>180 || hysteresis<0 || hysteresis>15 ||
            targetTemperature.HasValue && (Double.IsNaN(targetTemperature.Value) || targetTemperature.Value< -50 || targetTemperature.Value>150))
            throw new InvalidDataException("Управление остановлено. Получено неверное показание или кривая.");
        int safetyTemperature=hardware.Temperature();
        if (safetyTemperature<1 || safetyTemperature>115)
            throw new InvalidDataException("Управление остановлено. Защитный датчик температуры недоступен.");
        if (graph==null || !graph.Pack().SequenceEqual(curve.Pack()) ||
            regulator.DelaySeconds!=delay || regulator.Hysteresis!=hysteresis)
        {
            graph=curve;
            regulator.DelaySeconds=delay;
            regulator.Hysteresis=hysteresis;
            regulator.Reset();
        }
        double t=Math.Max(safetyTemperature,targetTemperature??safetyTemperature);
        // Keep a conservative floor even when the profile uses a different sensor.
        int safety=safetyTemperature>=85 ? 100 :
            safetyTemperature>=65 ? 50+(safetyTemperature-65)*5/2 : 35;
        int speed=Math.Min(hardware.Maximum,Math.Max(Math.Max(hardware.Minimum,safety),regulator.Calculate(graph,t,now)));
        foreach (int slot in fans)
        {
            bool alreadyOwned=owned.Contains(slot);
            bool automatic=hardware.Automatic(slot);
            if (alreadyOwned && automatic)
            {
                owned.Remove(slot);
                throw new InvalidOperationException("Драйвер или другая программа вернули автоматический режим.");
            }
            if (!alreadyOwned && !automatic)
                throw new InvalidOperationException("Другая программа заняла управление вентилятором.");
            if (!alreadyOwned) owned.Add(slot);
            if (!alreadyOwned || speed!=previous) hardware.Set(slot,speed);
        }
        previous=speed;
        return speed;
    }

    public void Dispose()
    {
        // Restore every affected fan, even if an earlier restoration fails.
        var errors=new List<string>();
        foreach (int slot in owned.ToArray())
        {
            Exception failure=null;
            for (int attempt=0;attempt<3;attempt++)
            {
                try
                {
                    // Call the restore API even if reading the policy fails.
                    hardware.Restore(slot);
                    if (!hardware.Automatic(slot)) throw new InvalidOperationException("Драйвер не подтвердил автоматический режим.");
                    owned.Remove(slot);
                    failure=null;
                    break;
                }
                catch (Exception e)
                {
                    failure=e;
                    if (attempt<2) Thread.Sleep(100);
                }
            }
            if (failure!=null) errors.Add("Вентилятор "+(slot+1)+" · "+failure.Message);
        }
        if (errors.Count!=0)
            throw new InvalidOperationException("Не удалось вернуть прежний режим. "+String.Join(" ",errors));
    }
}
