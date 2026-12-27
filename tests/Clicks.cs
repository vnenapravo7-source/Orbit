using System;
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
        Console.WriteLine("Click scheduler tests passed");
    }
}
