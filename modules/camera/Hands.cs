using System;

[Flags]
enum HandActions
{
    None=0,Palm=1,Victory=2,Fist=4,Shush=16,Horns=32,All=Palm|Victory|Fist|Shush|Horns
}

struct GestureDelays
{
    internal int Cover,Palm,Shush,Victory,Horns,Fist;
    internal static int Clamp(int value,int fallback)
    {
        return value>0?Math.Max(250,Math.Min(2500,value)):fallback;
    }
    internal int Milliseconds(Pose pose)
    {
        switch(pose)
        {
            case Pose.Cover:return Clamp(Cover,475);
            case Pose.Palm:return Clamp(Palm,925);
            case Pose.Shush:return Clamp(Shush,850);
            case Pose.Victory:return Clamp(Victory,900);
            case Pose.Horns:return Clamp(Horns,950);
            case Pose.Fist:return Clamp(Fist,1000);
            default:return 925;
        }
    }
}

sealed class GestureInfo
{
    public readonly Pose Pose;
    public readonly double Progress,Confidence;
    public readonly bool Fired;
    public readonly string Text;

    internal GestureInfo(Pose pose,double progress,double confidence,bool fired,string text)
    {
        Pose=pose;
        Progress=Clamp(progress);
        Confidence=Clamp(confidence);
        Fired=fired;
        Text=text;
    }
    static double Clamp(double x) {return x>0?Math.Min(1,x):0;}
}

struct HandDetection
{
    public float X,Y,Span,Upright,Confidence;
    public bool UncertainRelease,WeakProposal,Suppressed;
    public HandProjection Projection;
}

// Synchronizes raw camera frames, asynchronous landmarks and UI callbacks.
// A held gesture survives a change of output mode. Only fresh observations
// can re-arm it. A late inference result cannot undo a privacy command.
sealed class GestureStream
{
    readonly object gate=new object();
    readonly GestureLatch latch=new GestureLatch();
    readonly Action<Pose> action;
    readonly Action cover;
    readonly Action<GestureInfo> report;
    HandActions enabled;
    bool hidden,coverEnabled,obscured;
    long after,lastUi=-1000,queuedAt,feedbackUntil;
    Pose pending,shown;
    internal GestureStream(Action<Pose> command,Action onCover,Action<GestureInfo> update)
    {
        action=command;
        cover=onCover;
        report=update;
    }
    internal bool Tracks(HandActions gesture)
    {
        lock(gate)return (enabled&gesture)!=0;
    }
    internal void Configure(HandActions desired,bool black,bool lens,long now,GestureDelays delays=default(GestureDelays))
    {
        lock(gate)
        {
            bool retimed=!latch.Delays.Equals(delays);
            if(!retimed && desired==enabled && hidden==black && coverEnabled==lens)return;
            latch.Delays=delays;
            after=now;
            pending=Pose.None;
            if(retimed || enabled!=desired || hidden!=black)latch.CancelCandidate(hidden!=black);
            if(!lens)obscured=false;
            enabled=desired;
            hidden=black;
            coverEnabled=lens;
        }
    }
    internal bool Accept(Pose pose,HandActions current,bool black,bool lens,long now)
    {
        lock(gate)
        {
            if(pose==Pose.None || pending!=pose)return false;
            pending=Pose.None;
            return now>=queuedAt && now-queuedAt<1300 && hidden==black && coverEnabled==lens && enabled==current;
        }
    }
    void Show(Pose pose,double progress,double confidence,bool fired,long now,string text)
    {
        if(report==null || !fired && (now<feedbackUntil ||
           shown==pose && (now-lastUi<95 || pose==Pose.None)))return;
        if(fired)feedbackUntil=now+650;
        shown=pose;
        lastUi=now;
        report(new GestureInfo(pose,progress,confidence,fired,text));
    }
    void Queue(Pose pose,long now)
    {
        pending=pose;
        queuedAt=now;
        if(pose==Pose.Cover)cover();
        else action(pose);
    }
    bool Busy(long now)
    {
        if(pending==Pose.None)return false;
        if(now-queuedAt<1300)return true;
        pending=Pose.None;
        return false;
    }
    internal void Lens(bool fired,double progress,double confidence,long now)
    {
        lock(gate)
        {
            if(!coverEnabled || Busy(now))return;
            if(fired || progress>0)
            {
                if(!obscured)latch.CancelCandidate();
                obscured=true;
                after=now+320;
                Show(Pose.Cover,progress,confidence,fired,now,
                    fired?(hidden?"Объектив · вернуть кадр":"Объектив · скрыть кадр"):"Закройте объектив полностью");
                if(fired)Queue(Pose.Cover,now);
            }
            else if(obscured)
            {
                obscured=false;
                after=now+320;
                Show(Pose.None,0,0,false,now,"");
            }
        }
    }
    internal void Observe(Pose pose,HandDetection hand,bool detected,long stamp,long now)
    {
        lock(gate)
        {
            if(enabled==HandActions.None || stamp<after || now-stamp>430 || obscured || Busy(now))return;
            var allowed=hidden?enabled&(HandActions.Palm|HandActions.Fist|HandActions.Shush):enabled;
            if(hand.Suppressed)
            {
                latch.CancelCandidate();
                Show(Pose.None,0,0,false,now,"");
                return;
            }
            var fired=latch.Observe(pose,hand,detected,allowed,stamp);
            var what=fired!=Pose.None?fired:latch.Current;
            if(what==Pose.None && detected && !hand.WeakProposal && hand.Confidence>.78f &&
                !GestureLatch.Raised(pose,hand.Upright) && hand.Upright>=-1)
            {
                bool open=pose==Pose.Palm && (allowed&HandActions.Palm)!=0;
                bool sign=(pose==Pose.Victory && (allowed&HandActions.Victory)!=0) ||
                    (pose==Pose.Horns && (allowed&HandActions.Horns)!=0);
                if(open || sign)
                {
                    Show(pose,0,hand.Confidence,false,now,
                        "Поверните кисть пальцами вверх");
                    return;
                }
            }
            string text="";
            switch(what)
            {
                case Pose.Palm:
                    text=fired!=Pose.None?(hidden?"Ладонь · вернуть кадр":"Ладонь · скрыть кадр"):"Держите ладонь неподвижно";
                    break;
                case Pose.Victory:
                    text=fired!=Pose.None?"Знак V · снимок":"Удерживайте знак V";
                    break;
                case Pose.Fist:
                    text=fired!=Pose.None?"Кулак · завершить запись":"Удерживайте кулак";
                    break;
                case Pose.Shush:
                    text=fired!=Pose.None?"Тшш · переключить микрофон":"Держите палец у губ";
                    break;
                case Pose.Horns:
                    text=fired!=Pose.None?"Коза · начать запись":"Удерживайте «Козу»";
                    break;
            }
            if(fired==Pose.None && latch.Held)text="Опустите руку перед повтором";
            Show(what,latch.Progress,hand.Confidence,fired!=Pose.None,now,text);
            if(fired!=Pose.None)Queue(fired,now);
        }
    }
}
