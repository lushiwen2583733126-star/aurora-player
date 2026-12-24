// SPDX-License-Identifier: GPL-3.0-or-later
// Original procedural wallpapers and multi-resolution application icon.
// Rebuild with Artwork.cmd. No downloads, fonts, clip art or external images.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

class Artwork
{
    const int W=2400,H=1000;
    struct RGB
    {
        public double r,g,b;
        public RGB(double x,double y,double z){r=x;g=y;b=z;}
        public static RGB operator +(RGB a,RGB b){return new RGB(a.r+b.r,a.g+b.g,a.b+b.b);}
        public static RGB operator *(RGB a,double f){return new RGB(a.r*f,a.g*f,a.b*f);}
        public int Value(double noise=0){return unchecked((int)0xff000000)| (Byte(r+noise)<<16)|(Byte(g+noise)<<8)|Byte(b+noise);}
        static int Byte(double x){return (int)Math.Min(255,Math.Max(0,x));}
    }
    static RGB C(int rgb){return new RGB((rgb>>16)&255,(rgb>>8)&255,rgb&255);}
    static double Clamp(double x){return Math.Max(0,Math.Min(1,x));}
    static double Smooth(double x){x=Clamp(x);return x*x*(3-2*x);}
    static RGB Blend(RGB a,RGB b,double f){f=Clamp(f);return a*(1-f)+b*f;}
    static double Hash(int a,int b){
        unchecked{
            uint k=(uint)(a*76127+b*293999);
            k=(k^(k>>13))*0x7feb352dU;
            k=(k^(k>>16))*0x846ca68bU;
            return ((k^(k>>16)) & 0xFFFFFF)/16777216.0;
        }
    }
    static double Noise(double a,double b){
        int x=(int)Math.Floor(a),y=(int)Math.Floor(b);
        double t=Smooth(a-x),u=Smooth(b-y);
        return ((1-t)*Hash(x,y)+t*Hash(x+1,y))*(1-u)+((1-t)*Hash(x,y+1)+t*Hash(x+1,y+1))*u;
    }
    static double Fbm(double a,double b){
        double c=0, k=.57;
        for(int j=0;j<5;j++){c+=Noise(a,b)*k;a=a*2.045+13;b=b*2.065+77;k*=.47;}
        return c;
    }
    static double Sq(double x){return x*x;}
    static double Fall(double d,double size){return Math.Exp(-Sq(d/size));}
    static double Ridge(double x,int j,int seed){
        double a=41*j+13*seed;
        double large=.64-.055*Math.Cos((6+j)*x+a)-.046*Math.Sin(x*15+a);
        double peak=.13*Fall(x-(.84-j*.09+.035*seed),.07);
        return large+j*.046-(j==1 ? peak : 0)+.22*(Fbm(x*10+a,seed+j*51)-.5)
            +.036*(Fbm(x*63+21*j,seed+31)-.5)+.005*(Noise(x*340,j)-.5);
    }
    static RGB[] Draw(int style){
        int water=780;
        double mx=style==0?.753:style==1?.686:.78;
        double my=style==0?.385:style==1?.505:.317;
        double radius=style==0?.052:style==1?.071:.094;
        var img=new RGB[W*H];
        var pal = new[]{
            new[]{0x060d29,0x142957,0x438daf,0x8ce7cc,0xa3ffe5,0x143652,0x112741,0x0b1a30,0x060e1e},
            new[]{0x1d183e,0x804f7f,0xe98079,0xffc78a,0xffdfae,0x7b415b,0x432c51,0x251d3d,0x110e24},
            new[]{0x070d2a,0x222965,0x5357b1,0x6eaad7,0xc5c7ff,0x29376d,0x132355,0x13193a,0x080e24}
        }[style].Select(C).ToArray();
        Parallel.For(0,W, ix=>{
            double x=ix/(double)W;
            var ridges=Enumerable.Range(0,4).Select(j=>Ridge(x,j,style)).ToArray();
            for(int iy=0;iy<water;iy++){
                double y=iy/(double)H;
                double dx=(x-mx)*W/H,dy=y-my,dist=Math.Sqrt(dx*dx+dy*dy);
                double dust=Fbm(5*x,4*y+style*37);
                double haze=Fall(y-.57-.12*(x-.7),.215) * (.25+.9*Fall(x-mx,.31));
                RGB col=Blend(pal[0],pal[1],y*1.8+.21*x+.32*(dust-.5));
                col=Blend(col,pal[2],haze*.91+.23*dust);
                col=Blend(col,pal[3],.74*Fall(y-.67,.097)*(.4+.65*Fall(x-.72,.25)));
                if(style!=1){
                    for(int j=0;j<3;j++){
                        double t=x+(y-.3)*(.079+.12*(x-.65));
                        double wave=.23+.127*Math.Sin(t*8.3+1.1+j*.85)+.024*Math.Cos(t*31-j*.71)+.012*Math.Sin(t*54+.8);
                        if(j==1)wave=.44+.134*Math.Cos(t*7.8+1.33)+.047*Math.Sin(t*29.7)-.035*Math.Cos(t*16);
                        if(j==2)wave=.19+.12*Math.Sin(t*8.3+.1)+.073*Math.Cos(t*15-2);
                        double a=wave-y+.031*(Noise(t*41,33+j)-.5);
                        double curtain=Fbm(t*146,j*53+2.7*y)*.84+.38*Noise(t*357,j);
                        double envelope=Fall(x-(j==1?.69:j==2?.88:.49), j==2?.17:.32);
                        double glow=Smooth((a+.039)/.081)*Math.Exp(-Math.Max(0,a)*(6.2+4*curtain))*(.55+curtain)
                            +.22*Fall(a,.095)+.15*Fall(a,.021);
                        var green=style==0 ? C(0x21f6af):C(0x1587df);
                        var violet=style==0 ? C(0x8057cf):C(0xad4bfc);
                        var color=Blend(green,violet,Smooth((a+.016)*3.8+.27*Math.Sin(12*t)+j*.105));
                        col+=color*(glow*envelope*(j==0?.69:j==1?.46:.32)*(style==2?.6:1));
                    }
                    double milky=Fall(y+1.75*(x-.74)-.32,.12)*Math.Pow(dust,2);
                    col+=C(0x9694db)*(milky*.5);
                }else{
                    double streak=Fbm(x*6+5,y*36+.9*Math.Cos(9*x))-.5;
                    col+=C(0xf2725b)*(streak*.65*Fall(y-.38,.28));
                }
                col+=pal[4]*(.22*Fall(dist,radius*2.6)+.33*Fall(dist,radius*1.32));
                if(dist<radius){
                    double surface=.1*Fbm(ix*.05,iy*.05);
                    col=Blend(pal[4],C(0xfff8e8),.84-.45*dy/radius-surface);
                    if(style==2)col=Blend(col,C(0x6977cc),Smooth((-.79*dx+.2*dy)/radius+.58)*.93);
                }
                double cloud=Fbm(ix*.003,iy*.024+Noise(x*4,style)*2.2);
                double m=Smooth((cloud-.43)*4)*Fall(y-.55,.106);
                col=Blend(col,pal[3],m*.37);
                for(int j=0;j<4;j++){
                    double z=y-ridges[j];
                    if(z<0)continue;
                    double side=Ridge(x+.0045*(j%2==0?-1:1),j,style)-ridges[j];
                    double striation=Fbm(130*x+24*y+9*dust,20*y);
                    double light=Smooth(.45+side*32+1.38*(striation-.5)-z*6);
                    double rim=Smooth((.665-y)*9+side*6+.41*(striation-.5));
                    col=Blend(pal[j+5],pal[3],(.05+.28*light)*Math.Max(0,.94-j*.22)+rim*light*.42);
                    col=Blend(col,pal[4],Fall(y-.752,.033)*(.11-.02*j));
                    if(j==2 && style!=1 && iy>708 && iy<768 && Hash(ix,iy)>0.9993)col+=C(0xffb264)*.86;
                }
                img[iy*W+ix]=col;
            }
        });
        var rand=new Random(411+style);
        for(int k=0;k<(style==1?490:2700);k++){
            int a=rand.Next(4,W-4),b=rand.Next(1,510);
            double r=.15+Math.Pow(rand.NextDouble(),7)*1.9;
            double q=.94*rand.NextDouble()*(1-b/565.0);
            var tint=k%5==0?C(0xffdab4):C(0xd0f2ff);
            for(int j=-3;j<=3;j++)for(int i=-3;i<=3;i++){
                int index=(b+j)*W+a+i;
                if(index>=0)img[index]+=tint*(q*Math.Exp(-(i*i+j*j)/(r*r)));
            }
        }
        Parallel.For(water,H,iy=>{
            double t=(iy-water)/(double)(H-water);
            for(int ix=0;ix<W;ix++){
                double x=ix/(double)W;
                double shimmer=Noise(ix*.019,iy*1.7),wave=Noise(ix*.07+3.0,iy*.41);
                int row=(int)Math.Min(water-1,water-(iy-water)*1.43+(shimmer-.5)*(12+t*96)+(wave-.5)*t*61);
                var mirror=img[W*row+ix];
                double ripples=.64-.27*t+(shimmer-.5)*.33;
                var lake=mirror*ripples+pal[1]*(.28-t*.15);
                lake+=pal[4]*(Fall(x-mx,.008+t*.047)*Smooth((wave-.44)*4)*.57);
                img[iy*W+ix]=lake;
            }
        });
        return img;
    }

    static void Make(int theme,string path){
        var pixels=Draw(theme);
        using(var img=new Bitmap(W,H,PixelFormat.Format32bppArgb)){
            var data=img.LockBits(new Rectangle(0,0,W,H),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
            var rows=new int[W*H];
            Parallel.For(0,H,y=>{
                for(int x=0;x<W;x++)
                    rows[y*W+x]=(pixels[y*W+x]*(.99-.15*Sq(2.0*x/W-1))).Value((Hash(x,y)-.5)*5.4);
            });
            Marshal.Copy(rows,0,data.Scan0,rows.Length);
            img.UnlockBits(data);
            using(var g=Graphics.FromImage(img)){
                g.SmoothingMode=SmoothingMode.AntiAlias;
                var r=new Random(9+theme*71);
                for(int bank=0;bank<2;bank++){
                    using(var brush=new SolidBrush(Color.FromArgb(bank==0?255:253,theme==1?23:4,theme==1?14:13,theme==1?36:25))){
                        for(int x=0;x<W;x++){
                            double t=(double)x/W;
                            double h=825+bank*100-170*Fall(t-.05,.21)-87*Fall(t-.997,.061)+Fbm(20*t,bank*52)*46;
                            double fade=Clamp((Math.Abs(t-.597)-.25)*6.1)+(t>.921?.42:0);
                            if(fade<.01)continue;
                            int height=(int)(h+(1-Clamp(fade))*210);
                            g.FillRectangle(brush,x,height,1,H-height);
                            if(r.Next(5)!=0) continue;
                            int l=(int)((r.Next(18,95)+bank*72)*fade*(.4+Fbm(50*t,bank)));
                            if(l<8)continue;
                            int tip=height-l;
                            g.FillRectangle(brush,x,tip,Math.Max(1,l/75),l+5);
                            for(int y=2;y<l*.94;y+=2){
                                float dx=(float)(y*(.059+r.NextDouble()*.12));
                                g.FillPolygon(brush,new[]{new PointF(x,tip+y-3),new PointF(x-dx,tip+y+dx*.56f),
                                    new PointF(x+dx*.78f,tip+y+dx*.45f)});
                            }
                        }
                    }
                }
            }
            var encoder=ImageCodecInfo.GetImageEncoders().Single(e=>e.MimeType=="image/jpeg");
            using(var args=new EncoderParameters(1)){
                args.Param[0]=new EncoderParameter(System.Drawing.Imaging.Encoder.Quality,93L);
                img.Save(path,encoder,args);
            }
        }
    }
    static void Icon(string path){
        var sizes=new[]{16,24,32,48,64,128,256};
        var blobs=sizes.Select(s=>{
            using(var b=new Bitmap(s,s))using(var g=Graphics.FromImage(b))using(var ms=new MemoryStream()){
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.ScaleTransform(s/256f,s/256f);
                using(var fill=new LinearGradientBrush(new Point(34,32),new Point(212,224),Color.FromArgb(19,54,72),Color.FromArgb(10,15,30)))
                using(var tile=new GraphicsPath()){
                    tile.AddArc(4,4,102,102,180,90);tile.AddArc(150,4,102,102,270,90);
                    tile.AddArc(150,150,102,102,0,90);tile.AddArc(4,150,102,102,90,90);tile.CloseFigure();
                    g.FillPath(fill,tile);
                }
                using(var glow=new LinearGradientBrush(new Point(55,42),new Point(204,209),Color.FromArgb(146,255,209),Color.FromArgb(63,200,225)))
                    g.FillPolygon(glow,new[]{new Point(31,197),new Point(126,42),new Point(149,42),new Point(229,197),
                        new Point(185,197),new Point(136,101),new Point(78,197)});
                using(var white=new SolidBrush(Color.White))
                    g.FillPolygon(white,new[]{new Point(115,151),new Point(157,175),new Point(115,199)});
                b.Save(ms,ImageFormat.Png);
                return ms.ToArray();
            }
        }).ToArray();
        using(var f=new BinaryWriter(File.Create(path))){
            f.Write((short)0);f.Write((short)1);f.Write((short)sizes.Length);
            int offset=6+16*sizes.Length;
            for(int i=0;i<sizes.Length;i++){
                f.Write((byte)sizes[i]);f.Write((byte)sizes[i]);f.Write((short)0);
                f.Write((short)1);f.Write((short)32);f.Write(blobs[i].Length);f.Write(offset);offset+=blobs[i].Length;
            }
            foreach(var blob in blobs)f.Write(blob);
        }
    }
    static void Main(string[] args){
        Icon(Path.Combine(args[0],"Aurora.ico"));
        for(int i=0;i<3;i++)Make(i,Path.Combine(args[0],"sky"+i+".jpg"));
    }
}
