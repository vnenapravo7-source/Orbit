using System;

// A second field of view can recover a moving hand that disappeared
// from the primary mask. Both predictions must describe the same frame.
// The secondary one must never be shown as a whole (e.g. chair backs).
sealed class MatteContext
{
    const int N=192,Area=N*N,Inset=42,Span=N-2*Inset;
    readonly float[] input=new float[3*Area];
    readonly byte[] second=new byte[Area],selection=new byte[Area];
    readonly int[] queue=new int[Area],color=new int[Area];
    readonly int[] index=new int[N],mix=new int[N];
    readonly int[] projected=new int[N],factor=new int[N];

    internal MatteContext()
    {
        for(int i=0;i<N;i++)
        {
            double at=Math.Max(0,Math.Min(N-1,(i-Inset+.5)*N/Span-.5));
            int a=index[i]=Math.Min(N-2,(int)at);
            mix[i]=(int)Math.Round((at-a)*256);
            double back=Math.Max(Inset,Math.Min(Inset+Span-1,Inset+(i+.5)*Span/N-.5));
            int b=projected[i]=Math.Min(Inset+Span-2,(int)back);
            factor[i]=(int)Math.Round((back-b)*256);
        }
    }

    // Centre-aligned resampling with replicated edges. The outer border
    // provides context only and is never projected onto the final image.
    internal float[] Input(float[] rgb)
    {
        if(rgb.Length!=3*Area)throw new ArgumentException("rgb");
        for(int c=0;c<3;c++)
        for(int y=0;y<N;y++)
        {
            int row=c*Area+index[y]*N,offset=c*Area+y*N,v=mix[y];
            for(int x=0;x<N;x++)
            {
                int k=row+index[x],u=mix[x];
                float a=rgb[k]*(256-u)+rgb[k+1]*u;
                float b=rgb[k+N]*(256-u)+rgb[k+N+1]*u;
                input[offset+x]=(a*(256-v)+b*v)*(1f/65536);
            }
        }
        return input;
    }

    static int Channel(float f){return (int)(f*127.5f+128);}
    static int Distance(int a,int b)
    {
        return Math.Max(Math.Abs((a>>16)-(b>>16)),Math.Max(
            Math.Abs((a&255)-(b&255)),Math.Abs(((a>>8)&255)-((b>>8)&255))));
    }

    // Compare the colour of the proposal to nearby pixels which both
    // views classify the same way. Reject a patch if it is better
    // explained by the background. Use local colours, no skin-tone rule.
    bool Supported(byte[] first,int count)
    {
        if(count<Area/384 || count>Area/12)return false;
        // Never introduce a separate floating object. A real repair must
        // have a shared edge with the original silhouette.
        int contacts=0;
        for(int i=0;i<count && contacts<3;i++)
        {
            int p=queue[i];
            if(p>=N && first[p-N]>96 || p+N<Area && first[p+N]>96 ||
                p%N>0 && first[p-1]>96 || p%N<N-1 && first[p+1]>96)contacts++;
        }
        if(contacts<3)return false;
        int fg=0,bg=0,agree=0,votes=0;
        int stride=Math.Max(1,count/112);
        for(int i=0;i<count;i+=stride)
        {
            int p=queue[i],x=p%N,y=p/N,front=0,back=0;
            for(int j=-20;j<=20;j+=3)
            for(int k=-20;k<=20;k+=3)
            {
                if((uint)(x+k)>=N || (uint)(y+j)>=N)continue;
                int q=p+j*N+k;
                bool body=first[q]>202 && second[q]>118,room=first[q]<46 && second[q]<54;
                if(!body && !room)continue;
                int w=60-Math.Abs(j)-Math.Abs(k)-Distance(color[p],color[q]);
                if(body)front=Math.Max(front,w);
                else back=Math.Max(back,w);
            }
            fg+=Math.Min(32,front);
            bg+=Math.Min(32,back);
            if(Math.Min(32,front)>back+9)agree++;
            votes++;
        }
        return bg<18*votes && fg>bg+6*votes && agree*3>votes;
    }

    void Add(int p,ref int count)
    {
        if(selection[p]!=1)return;
        selection[p]=2;
        queue[count++]=p;
    }

    readonly byte[] affinity=new byte[Area];

    void Trim(byte[] first)
    {
        for(int p=0;p<Area;p++)
        {
            if(selection[p]<=2){affinity[p]=0;continue;}
            int front=0,back=0,x=p%N,y=p/N;
            for(int j=Math.Max(0,y-18);j<=Math.Min(y+18,N-1);j+=2)
            for(int i=Math.Max(0,x-18);i<=Math.Min(x+18,N-1);i+=2)
            {
                int q=j*N+i;
                bool body=first[q]>170 && second[q]>104,room=first[q]<36 && second[q]<86;
                if(!body && !room)continue;
                int score=60-Math.Abs(j-y)-Math.Abs(i-x)-Distance(color[p],color[q]);
                if(body)front=Math.Max(front,score);
                else back=Math.Max(back,score);
            }
            int gain=230+(Math.Max(33,front)-back)*13;
            affinity[p]=(byte)Math.Max(0,Math.Min(255,gain));
        }
        for(int p=0;p<Area;p++)
        {
            if(selection[p]<=2)continue;
            int x=p%N,y=p/N;
            int score=affinity[p]*4;
            if(x>0)score+=affinity[p-1];else score+=affinity[p];
            if(x<N-1)score+=affinity[p+1];else score+=affinity[p];
            if(y>0)score+=affinity[p-N];else score+=affinity[p];
            if(y<N-1)score+=affinity[p+N];else score+=affinity[p];
            selection[p]=(byte)Math.Min(selection[p],(score+4)>>3);
        }
    }

    internal bool Repair(PersonMask mask,float[] scores,float[] rgb)
    {
        if(scores.Length!=Area*2 || rgb.Length!=Area*3)throw new ArgumentException("matte context");
        var first=mask.Alpha;
        int candidates=0;
        var extra=new PersonMask(scores,mask.Time,null).Alpha;
        for(int y=0,p=0;y<N;y++)
        {
            int row=projected[y]*N,v=factor[y];
            for(int x=0;x<N;x++,p++)
            {
                int k=row+projected[x],u=factor[x];
                int a=extra[k]*(256-u)+extra[k+1]*u;
                int b=extra[k+N]*(256-u)+extra[k+N+1]*u;
                int value=(a*(256-v)+b*v+32768)>>16;
                second[p]=(byte)value;
                selection[p]=(byte)(value>212 && value>first[p]+122?1:0);
                candidates+=selection[p];
            }
        }
        // An entire new silhouette or a scene change is not a missed limb.
        // Bound the worst case even on a very fragmented prediction.
        if(candidates<Area/384 || candidates>Area/8)return false;
        for(int p=0;p<Area;p++)
            color[p]=Channel(rgb[p])<<16|Channel(rgb[p+Area])<<8|Channel(rgb[p+2*Area]);
        bool found=false;
        for(int p=0;p<Area;p++)
        {
            if(selection[p]!=1)continue;
            int count=0;
            Add(p,ref count);
            for(int i=0;i<count;i++)
            {
                int q=queue[i];
                if(q>=N)Add(q-N,ref count);
                if(q+N<Area)Add(q+N,ref count);
                if(q%N!=0)Add(q-1,ref count);
                if(q%N!=N-1)Add(q+1,ref count);
            }
            if(!Supported(first,count))continue;
            for(int i=0;i<count;i++)selection[queue[i]]=255;
            found=true;
        }
        if(!found)return false;
        // Feather over the adjacent uncertain band. Never carry the
        // new shape into the following exposure as a hard silhouette.
        for(int p=0;p<Area;p++)
        {
            if(selection[p]!=255)continue;
            int x=p%N,y=p/N;
            for(int j=Math.Max(0,y-3);j<=Math.Min(N-1,y+3);j++)
            for(int i=Math.Max(0,x-3);i<=Math.Min(N-1,x+3);i++)
            {
                int q=j*N+i;
                int d=Math.Max(Math.Abs(i-x),Math.Abs(j-y));
                selection[q]=(byte)Math.Max(selection[q],256-56*Math.Max(1,d));
            }
        }
        Trim(first);
        for(int p=0;p<Area;p++)
        {
            if(selection[p]<=2 || second[p]<=first[p])continue;
            int rise=((second[p]-first[p])*(selection[p]+1)+128)>>8;
            first[p]+=(byte)rise;
            if(rise>32)
            {
                if(mask.Recovered==null)mask.Recovered=new byte[Area];
                mask.Recovered[p]=first[p];
            }
        }
        return true;
    }
}

// A second view is useful only while the whole inference fits the
// exposure budget. Recheck measured cost after a quiet period: the first
// few frames may include shader setup, or CPU load may drop later.
sealed class MatteBudget
{
    int warm,late,cooldown,probes;
    bool enabled,limited,trial;
    double primary,extraCost;

    internal bool Begin(double available,double elapsed)
    {
        if(available<=0)
        {
            warm=late=cooldown=probes=0;
            enabled=limited=trial=false;
            extraCost=0;
            return false;
        }
        primary=Math.Max(0,elapsed);
        trial=false;
        if(primary>=available)
        {
            warm=0;
            return false;
        }

        if(!limited && available>=25)enabled=true;
        if(enabled)return true;
        if(!limited)
        {
            warm=primary<available*.39 ? warm+1 : 0;
            if(warm<3)return false;
            enabled=true;
            return true;
        }

        if(cooldown>0)
        {
            cooldown--;
            return false;
        }
        if(primary>=available*.52)
        {
            warm=0;
            return false;
        }

        // If recent timings fit, recover quickly. When those timings are
        // stale, still allow bounded probes to learn today's cost.
        warm++;
        int needed=primary+extraCost<=available*.87 ? 3 : 12;
        if(warm<needed)return false;
        warm=0;
        trial=true;
        return true;
    }

    internal void Complete(double available,double elapsed)
    {
        double cost=Math.Max(0,elapsed-primary);
        extraCost=extraCost==0 ? cost : extraCost*.75+cost*.25;
        if(trial)
        {
            if(elapsed<=available*.95)
            {
                enabled=true;
                probes=0;
            }
            else
            {
                probes=Math.Min(4,probes+1);
                cooldown=6*probes;
            }
            return;
        }
        late=elapsed>available ? late+1 : Math.Max(0,late-1);
        if(late<3)return;
        enabled=false;
        limited=true;
        warm=late=0;
        cooldown=8;
    }
}
