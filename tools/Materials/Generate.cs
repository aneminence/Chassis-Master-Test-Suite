// Offline only. Run from the repository root with the .NET 10 Windows Desktop SDK:
// dotnet run --project tools/Materials/Materials.csproj -c Release
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static System.Math;

internal static class Materials
{
    const int Width = 2560, Height = 1440;
    static readonly double[] Noise = MakeNoise();

    static double[] MakeNoise()
    {
        var random = new Random(151);
        var noise = new double[512 * 512];
        for (int i = 0; i < noise.Length; i++) noise[i] = random.NextDouble() * 2 - 1;
        return noise;
    }

    static double Mix(double a, double b, double t) => a + t * (b - a);
    static double Smooth(double t) => t * t * (3 - 2 * t);
    static double Field(double x, double y)
    {
        int col = (int)Floor(x), row = (int)Floor(y);
        double u = Smooth(x - col), v = Smooth(y - row);
        int a = col & 511, b = (col + 1) & 511, c = (row & 511) << 9, d = ((row + 1) & 511) << 9;
        return Mix(Mix(Noise[c+a], Noise[c+b], u), Mix(Noise[d+a], Noise[d+b], u), v);
    }

    static double Line(double t) => 1 / (1 + t*t);
    static byte Channel(double c) => (byte)Clamp(c + .5, 0, 255);

    // Coarse folds, mineral laminae and a narrow broken seam follow the same field.
    static (double body, double seam) Stone(double x, double y)
    {
        double u = x + .33*y, v = y - .24*x;
        double fold = 119*Field(u/525+3,v/401) + 52*Field(u/246,v/178+6);
        double flow = v + fold + 13*Field(u/103,v/79) + 3*Field(u/34,v/19) + Field(u/9,v/8);
        double strata = Field(u/237,flow/30+4);
        double f = flow + 6*strata + 2*Field(u/48,flow/10);
        double grain = 7*Field(u/95,f/11) + 4*Field(u/68,f/4) + 3*Field(u/11,f/1.4);
        double luster = Field(u/412,flow/146);
        double body = 24 + 15*luster + 11*strata + grain + 13*Line(strata*14) + 7*Line(38*luster);
        double fracture = f + 16*Field(u/81,flow/95) + 2*Field(u/14,v/11) + .64*Field(u/4,v/3);
        double split = 16*Field(u/123,flow/70);
        double q = Sin((fracture-34)*PI/208)*208/PI;
        double strength = Clamp(.74 + .72*Field(u/57,f/29) + .26*Field(u/7,f/3), .08, 1);
        double filament = strength*Line(q/1.12) + .48*Line((q+split)/.64)*strength;
        double flecks = Max(0, Field(u/2.4,v/1.8) - .61)*Line(q/8);
        double seam = Min(1, filament + flecks*2.6 + .13*Line(q/5));
        return (body, seam);
    }

    // Quarter-sawn ebony. Uneven annual rings, open pores and a shallow burl.
    static double Ebony(double x, double y)
    {
        double u = x + .12*y, v = y - .11*x;
        double bend = 70*Field(u/578+11,v/206)+13*Field(u/201,v/88);
        double f = v + .62*bend + 12*Sin(u/257+v/127) + 1.1*Field(u/50,v/9);
        double r = Sqrt(Pow((u-490)/6,2) + Pow(v-358,2) + 240);
        f += 24*Line(r/78);
        double ring = f*.45+2*Field(u/247,f/36);
        double pores = Max(.0,-Field(u/18,f/1.13)-.28);
        return 25 + 9*Field(u/360,f/70) + 8*Field(u/200,f/17) + 6*Field(u/118,f/4.8)
            + 5*Field(u/90,f/1.5) + 3*Sin(ring) - 12*Line(Sin(ring*.5)*6) - 19*pores;
    }

    [STAThread]
    public static void Main()
    {
        const string dir = "Assets/Materials";
        if (!File.Exists("Chassis Master Test Suite.csproj")) throw new InvalidOperationException("Run from CMTS-Win.");
        Directory.CreateDirectory(dir);
        var stone = new byte[Width*Height*3];
        var gold = new byte[stone.Length];
        var wood = new byte[stone.Length];
        Parallel.For(0, Height, y =>
        {
            for (int x = 0; x < Width; x++)
            {
                int i = 3*(y*Width+x);
                double tooth = 3.0*Field(x*1.13,y*1.07);
                var (s,m) = Stone(x,y);
                double w = Ebony(x,y)+tooth;
                s += tooth;
                stone[i] = stone[i+1] = stone[i+2] = Channel(s+16*m);
                gold[i] = Channel(s+33*m); gold[i+1]=Channel(s+106*m); gold[i+2]=Channel(s+160*m);
                wood[i] = wood[i+1] = wood[i+2] = Channel(w);
            }
        });
        void Write(string id,byte[] data)
        {
            var image = BitmapSource.Create(Width,Height,96,96,PixelFormats.Bgr24,null,data,Width*3);
            var jpeg = new JpegBitmapEncoder { QualityLevel=95 };
            jpeg.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(Path.Combine(dir,id+".jpg"));
            jpeg.Save(output);
        }
        Write("Obsidian",stone);
        Write("GoldVein",gold);
        Write("Ebony",wood);
    }
}
