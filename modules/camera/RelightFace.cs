using System;
using System.Drawing;

sealed partial class Relight
{
    bool detailed;
    static bool Valid(RectangleF r)
    {
        return r.Width>=.026f && r.Width<=1.35f && r.Height>=.034f && r.Height<=1.45f &&
               r.Right>.02f && r.Bottom>.02f && r.Left<.98f && r.Top<.98f;
    }

    // 468 face vertices and optional irises. XY are normalized to the frame.
    // FaceMesh depth is in units of frame width, positive away from the lens.
    static RectangleF MeshBounds(float[] mesh)
    {
        if(mesh==null || mesh.Length<468*3)return RectangleF.Empty;
        float left=2,right=-1,top=2,bottom=-1,minZ=2,maxZ=-2;
        for(int i=0;i<468*3;i+=3)
        {
            float x=mesh[i],y=mesh[i+1],z=mesh[i+2];
            if(!(x>=-.6f && x<=1.6f && y>=-.6f && y<=1.6f && Math.Abs(z)<=1.5f))
                return RectangleF.Empty;
            left=Math.Min(left,x);right=Math.Max(right,x);
            top=Math.Min(top,y);bottom=Math.Max(bottom,y);
            minZ=Math.Min(minZ,z);maxZ=Math.Max(maxZ,z);
        }
        var bounds=RectangleF.FromLTRB(left,top,right,bottom);
        if(!Valid(bounds) || maxZ-minZ<.006f*bounds.Width || maxZ-minZ>1.8f*bounds.Width)
            return RectangleF.Empty;
        return bounds;
    }

    // Reconstruct a continuous depth field from weighted local samples.
    // A compact kernel avoids hard triangles on profiles and does not rely
    // on a particular triangulation or eye topology from a third-party SDK.
    void Depth(float[] mesh,RectangleF bounds)
    {
        if(meshZ==null){meshZ=new float[n];meshWeight=new float[n];}
        else {Array.Clear(meshZ,0,n);Array.Clear(meshWeight,0,n);}
        float radius=Math.Max(2,Math.Min(14,.125f*bounds.Width*w)),inv=1/(radius*radius);
        for(int i=0;i<468*3;i+=3)
        {
            float x=mesh[i]*w,y=mesh[i+1]*h,z=-mesh[i+2]*w;
            int left=Math.Max(0,(int)(x-radius)),right=Math.Min(w,(int)(x+radius));
            int top=Math.Max(0,(int)(y-radius)),bottom=Math.Min(h,(int)(y+radius));
            for(int j=top;j<=bottom;j++)
                for(int u=left,k=j*pitch+left;u<=right;u++,k++)
                {
                    float d=1-((u-x)*(u-x)+(j-y)*(j-y))*inv;
                    if(d<=0)continue;
                    float weight=d*d;
                    meshWeight[k]+=weight;
                    meshZ[k]+=z*weight;
                }
        }
        // Blur the weighted sums before division. Invalid pixels outside
        // the estimated face do not pull the depth towards zero.
        Blur(meshZ,1);
        Blur(meshWeight,1);
        for(int k=0;k<n;k++)
            if(meshWeight[k]>.001f)meshZ[k]/=meshWeight[k];
    }

    static bool Near(PointF p,RectangleF region)
    {
        return p.X>=region.Left-.2f*region.Width && p.X<=region.Right+.2f*region.Width &&
               p.Y>=region.Top-.2f*region.Height && p.Y<=region.Bottom+.2f*region.Height;
    }

    bool Face(RectangleF box,PointF[] points,float[] mesh,bool onlyFace)
    {
        detailed=false;
        var bounds=MeshBounds(mesh);
        if(!Valid(box))box=bounds;
        if(!Valid(box))return false;
        detailed=!bounds.IsEmpty;
        if(detailed)
        {
            var hit=RectangleF.Intersect(bounds,box);
            detailed=hit.Width*hit.Height>.36f*Math.Min(box.Width*box.Height,bounds.Width*bounds.Height);
        }
        if(detailed)Depth(mesh,bounds);
        if(faceZ==null){faceZ=new float[n];faceWeight=new float[n];}
        else {Array.Clear(faceZ,0,n);Array.Clear(faceWeight,0,n);}
        float cx=(box.Left+box.Width*.5f)*w,cy=(box.Top+box.Height*.47f)*h;
        float rx=box.Width*.58f*w,ry=box.Height*.62f*h;
        float cos=1,sin=0;
        float tipX=0,tipY=.1f,yaw=0,tilt=0;
        if(points!=null && points.Length>=5 && Near(points[0],box) && Near(points[1],box) &&
            Near(points[2],box) && Near(points[3],box) && Near(points[4],box))
        {
            float dx=(points[1].X-points[0].X)*w,dy=(points[1].Y-points[0].Y)*h;
            float eyeDistance=(float)Math.Sqrt(dx*dx+dy*dy);
            if(eyeDistance>.22f*rx && eyeDistance<1.6f*rx)
            {
                if(dx<0){dx=-dx;dy=-dy;}
                cos=dx/eyeDistance;sin=dy/eyeDistance;
                float ex=(points[0].X+points[1].X)*.5f*w,ey=(points[0].Y+points[1].Y)*.5f*h;
                float tx=points[2].X*w,ty=points[2].Y*h;
                float mx=(points[3].X+points[4].X)*.5f*w,my=(points[3].Y+points[4].Y)*.5f*h;
                float eyesToMouth=cos*(my-ey)-sin*(mx-ex);
                yaw=Math.Min(.65f,Math.Max(-.65f,(cos*(tx-ex)+sin*(ty-ey))/rx));
                if(eyesToMouth>.24f*ry)
                    tilt=Math.Min(.38f,Math.Max(-.38f,(cos*(ty-ey)-sin*(tx-ex))/eyesToMouth-.59f));
                tipX=Math.Min(.7f,Math.Max(-.7f,(cos*(tx-cx)+sin*(ty-cy))/rx));
                tipY=Math.Min(.57f,Math.Max(-.57f,(cos*(ty-cy)-sin*(tx-cx))/ry));
            }
        }
        float extent=1.15f*Math.Max(rx,ry)+3;
        int left=Math.Max(0,(int)(cx-extent)),right=Math.Min(w,(int)(cx+extent));
        int top=Math.Max(0,(int)(cy-extent)),bottom=Math.Min(h,(int)(cy+extent));
        for(int j=top;j<=bottom;j++)
            for(int i=left,k=j*pitch+left;i<=right;i++,k++)
            {
                float x=(cos*(i-cx)+sin*(j-cy))/rx,y=(cos*(j-cy)-sin*(i-cx))/ry;
                float d=x*x+y*y;
                if(d>1.22f)continue;
                float weight=Smooth((1-d)*2.65f);
                faceWeight[k]=weight;
                if(onlyFace)alpha[k]=weight;
                // Base ellipsoid tilted using the eye baseline and the nose.
                // A gentle bridge and orbital recess prevent a uniform disk
                // when only the five detection landmarks are available.
                float u=x-tipX,v=y-tipY;
                float ridge=.17f/(1+u*u*33+v*v*14);
                float eye=Math.Abs(u)-.36f,line=v+.31f;
                float socket=.055f/(1+eye*eye*22+line*line*35);
                float dome=.74f*(float)Math.Sqrt(Math.Max(.035f,1-.94f*d));
                faceZ[k]=rx*(dome+ridge-socket-.58f*x*yaw-.65f*y*tilt);
            }
        return true;
    }
}
