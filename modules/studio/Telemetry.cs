using System;
using System.Diagnostics;
using System.Globalization;

// Capture and encoder threads can run at different speeds. Count a frame as
// written only after Project.Append succeeds. A timeline reference to a still
// frame consumes a slot without implying a new picture.
sealed class StudioMeter
{
    internal struct Reading
    {
        internal int Received,Written,Fresh,Dropped;
        internal long DelayTicks;
        internal Reading Since(Reading previous)
        {
            return new Reading{
                Received=Received-previous.Received,
                Written=Written-previous.Written,
                Fresh=Fresh-previous.Fresh,
                Dropped=Dropped-previous.Dropped,
                DelayTicks=DelayTicks-previous.DelayTicks
            };
        }
        internal double DelayMs
        {
            get{return Fresh==0 ? 0 : 1000.0*DelayTicks/Stopwatch.Frequency/Fresh;}
        }
        internal bool Overloaded
        {
            get{return Dropped>0 && (long)Dropped*20>=Written+Dropped;}
        }
        static string Format(int count,double seconds)
        {
            return seconds<=0 ? "—" : (count/seconds).ToString("0.#",CultureInfo.CurrentCulture);
        }
        internal string Line(string name,double seconds,bool track)
        {
            string received=name+" · получено "+Format(Received,seconds)+" к/с";
            if(!track)return received+" · предпросмотр";
            string latency=Fresh>0 ? " · "+DelayMs.ToString("0.#",CultureInfo.CurrentCulture)+" мс" : "";
            string repeats=Written>Fresh ? " · повторов "+(Written-Fresh) : "";
            return received+" · записано "+Format(Fresh,seconds)+" к/с"+latency+
                repeats+(Dropped>0 ? " · пропущено "+Dropped : "");
        }
        internal string Speed(double seconds)
        {
            return seconds<=0 ? "—" : Math.Round(Fresh/seconds).ToString(CultureInfo.CurrentCulture);
        }
    }

    readonly object gate=new object();
    Reading counters;
    internal Reading Sample(){lock(gate)return counters;}
    internal void Received(){lock(gate)counters.Received++;}
    internal void Drop(int count){if(count>0)lock(gate)counters.Dropped+=count;}
    internal void Commit(long start,bool fresh)
    {
        long elapsed=fresh?Math.Max(0,Stopwatch.GetTimestamp()-start):0;
        lock(gate)
        {
            counters.Written++;
            if(fresh){counters.Fresh++;counters.DelayTicks+=elapsed;}
        }
    }
}
