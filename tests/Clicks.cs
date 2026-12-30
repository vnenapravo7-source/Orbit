using System;
using System.Drawing;
class ClickTests
{
    static void Check(bool success)
    {
        if (!success)
            throw new Exception("clicker regression");
    }
    static void Main()
    {
        var p = new ClickPlan(10, 3, 0);
        Check(p.Due(0));
        p.Count(0);
        Check(!p.Due(99) && p.Due(100));
        p.Count(100);
        p.Count(200);
        Check(p.Done(200) && !p.Due(400) && p.Sent == 3);
        p = new ClickPlan(5, 0, 1);
        p.Count(0);
        p.Count(700);
        Check(!p.Due(701) && p.Due(900) && p.Done(1000));
        try
        {
            new ClickPlan(0, 0, 0);
            throw new Exception("rate");
        }
        catch (ArgumentOutOfRangeException)
        {
        }
        // A press must persist across ticks but finish before the next
        // cycle, including on the fastest supported setting.
        p = new ClickPlan(40, 0, 0);
        Check(!p.ReleaseDue(0));
        p.Count(0);
        Check(!p.ReleaseDue(9) && p.ReleaseDue(10) && !p.Due(24) && p.Due(25));
        p.Count(25);
        Check(!p.ReleaseDue(26) && p.ReleaseDue(35));
        p.Count(375);
        Check(!p.Due(399) && p.Due(400));
        p = new ClickPlan(2, 1, 0);
        p.Count(15);
        Check(!p.ReleaseDue(54) && p.ReleaseDue(55) && p.Done(55));
        p = new ClickPlan(8,3,0,true);
        p.Count(0);
        Check(!p.Due(69) && p.Due(70));
        p.Count(70);
        Check(!p.Due(249) && p.Due(250));
        p.Count(250);
        Check(p.Done(250) && !p.Due(320) && p.Sent==3);
        p = new ClickPlan(2,0,1,true,100);
        p.Count(0);
        Check(p.Due(50));
        p.Count(50);
        Check(!p.Due(999) && p.Done(1000));
        p = new ClickPlan(40,0,0,true);
        p.Count(0);
        p.Released(31);
        Check(!p.Due(31) && !p.Due(35) && p.Due(36));
        p.Count(36);
        p.Released(220);
        Check(!p.Due(220) && p.Due(225));
        p.Count(225);
        Check(!p.Due(249) && p.Due(250));
        // Every combination must stay within the physical press limit,
        // including a one-click remainder in the final pair.
        foreach(bool pair in new[]{true,false})
            for(int rate=1;rate<=40;rate++)
            {
                p = new ClickPlan(rate,13,0,pair);
                bool down=false;
                long released=-10;
                for(int t=0;t<15000;t+=5)
                {
                    if(down && p.ReleaseDue(t))
                    {
                        down=false;
                        released=t;
                        p.Released(t);
                    }
                    if(!down && p.Due(t))
                    {
                        Check(t-released>=5);
                        p.Count(t);
                        down=true;
                    }
                }
                Check(p.Sent==13 && !down);
            }

        Check(Tool.ScalePoint(new Point(120, 60), 96, 144) == new Point(180, 90));
        Check(Tool.ScalePoint(new Point(180, 90), 144, 96) == new Point(120, 60));
        Check(Tool.ScalePoint(new Point(120, 60), 0, 0) == new Point(120, 60));

        IntPtr self=(IntPtr)1, app=(IntPtr)2, popup=(IntPtr)3, other=(IntPtr)4;
        Check(ClickPlan.AcceptTarget(true,self,app,app,app,app,app));
        Check(ClickPlan.AcceptTarget(true,self,app,app,popup,app,app));
        Check(ClickPlan.AcceptTarget(true,self,app,popup,popup,app,app));
        Check(!ClickPlan.AcceptTarget(true,self,app,other,other,other,other));
        Check(!ClickPlan.AcceptTarget(true,self,app,app,other,app,other));
        Check(!ClickPlan.AcceptTarget(true,self,app,popup,popup,popup,popup));
        Check(!ClickPlan.AcceptTarget(false,self,app,app,popup,app,self));
        Check(!ClickPlan.AcceptTarget(false,self,app,self,self,self,self));
        Check(!ClickPlan.AcceptTarget(false,self,app,app,IntPtr.Zero,app,IntPtr.Zero));
        Check(ClickPlan.AcceptTarget(false,self,app,app,other,app,other));
        Console.WriteLine("Click scheduler tests passed");
    }
}
