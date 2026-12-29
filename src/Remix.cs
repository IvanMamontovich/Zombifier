using System.IO;
using System.Diagnostics;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Zombifier;

record Cue(double Start,double End,string Text);
class Remix
{
    const int Rate=44100, Hop=441;
    public static readonly string Tools=Path.Combine(AppContext.BaseDirectory,"speech");
    public static bool Ready=>File.Exists(Path.Combine(Tools,"whisper-cli.exe")) && File.Exists(Path.Combine(Tools,"model.bin"));
    public static readonly string[] Names=typeof(Remix).Assembly.GetManifestResourceNames()
        .Where(x=>x.EndsWith(".wav") && !x.StartsWith("bg.")).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
    public static readonly float[][] Background=typeof(Remix).Assembly.GetManifestResourceNames()
        .Where(x=>x.StartsWith("bg.")).OrderBy(x=>x,StringComparer.Ordinal).Select(ReadResource).ToArray();
    public static float[] Recording(int id)=>ReadResource(Names[id]);
    static float[] ReadResource(string name){
        using var stream=typeof(Remix).Assembly.GetManifestResourceStream(name)!;
        using var reader=new WaveFileReader(stream);
        var audio=reader.ToSampleProvider();
        var data=new float[reader.Length/2];
        int n=0;
        while(n<data.Length){
            int k=audio.Read(data,n,data.Length-n);
            if(k==0)throw new EndOfStreamException();
            n+=k;
        }
        return data;
    }
    public double Bpm;
    public List<Cue> Words=[];
    public List<Cue> Beats=[];
    public string Info="";
    public float[] Data;
    public double Duration=>Data.Length/(2.0*Rate);
    static float[] Read(string file,int seconds,Action<int>? report=null)
    {
        using var r=new AudioFileReader(file);
        if(r.TotalTime.TotalSeconds>seconds) throw new Exception($"Максимум {seconds} с");
        ISampleProvider p=r;
        if(p.WaveFormat.Channels==1)p=p.ToStereo();
        if(p.WaveFormat.Channels!=2)throw new Exception("Потрібен моно або стереофайл");
        if(p.WaveFormat.SampleRate!=Rate)p=new WdlResamplingSampleProvider(p,Rate);
        var a=new float[(int)((r.TotalTime.TotalSeconds+2)*Rate)*2];
        int n=0,k;
        while(n<a.Length && (k=p.Read(a,n,Math.Min(16384,a.Length-n)))>0){
            n+=k;
            report?.Invoke((int)(60L*n/a.Length));
        }
        if(n==a.Length)throw new Exception("Не вдалося визначити довжину файлу");
        Array.Resize(ref a,n);
        return a;
    }
    public Remix(string file,Action<int>? report=null)
    {
        Data=Read(file,900,report);
        if(Duration<2)throw new Exception("Трек має тривати хоча б 2 с");
        int count=Data.Length/(2*Hop);
        var power=new double[count];
        var onset=new double[count];
        float low=0,baseLine=0;
        double prev=0;
        for(int i=0;i<count;i++){
            if(i%100==0)report?.Invoke(60+30*i/count);
            double bass=0;
            for(int j=i*Hop*2;j<(i+1)*Hop*2;j+=2){
                float m=(Data[j]+Data[j+1])*.5f;
                low+=.023f*(m-low);
                baseLine+=.35f*(m-baseLine);
                bass+=low*low;
                power[i]+=(baseLine-low)*(baseLine-low);
            }
            power[i]=Math.Sqrt(power[i]/Hop);
            double e=Math.Sqrt(bass/Hop)+power[i]*.55;
            onset[i]=Math.Max(0,e-prev);
            prev=.65*prev+.35*e;
        }
        // Autocorrelation of attacks, including the second beat.
        double best=-1,lag=50;
        for(int t=33;t<=86;t++){
            report?.Invoke(90+(t-33)/6);
            double score=0;
            for(int i=2*t;i<count;i++)score+=onset[i]*(onset[i-t]+.5*onset[i-2*t]);
            score*=1-.00017*(t-50)*(t-50);
            if(score>best){best=score;lag=t;}
        }
        Bpm=6000/lag;
        int phase=Enumerable.Range(0,(int)lag).MaxBy(k=>{
            double s=0;
            for(int i=k;i<count;i+=(int)lag)s+=onset[i];
            return s;
        });
        double threshold=power.Average()*.55;
        for(double pos=phase;pos<count-40;pos+=lag){
            int i=Enumerable.Range(Math.Max(0,(int)pos-6),13).MaxBy(j=>onset[j]);
            if(onset[i]>.003)pos+=.25*(i-pos);
            if(power[i]>.002)Beats.Add(new Cue(i*.01,i*.01+.4,""));
        }
        // Find isolated bursts of centre-channel energy with quiet edges.
        for(int i=4;i<count-42;i++){
            if(power[i]<Math.Max(.007,threshold)||power[i-1]>=threshold)continue;
            int end=i+19;
            while(end<i+41 && power[end]>threshold*.75)end++;
            if(power.Skip(i).Take(end-i).Average()>threshold*1.25){
                Words.Add(new Cue(i*.01,end*.01,"≈ вокал"));
                i=end;
            }
        }
        Info="Приблизні межі за звуком";
    }

    public void Transcribe(string dir,Action<int>? report=null)
    {
        string input=Path.Combine(dir,"voice.wav");
        
        {
            var mono=new Signal(Data);
            WaveFileWriter.CreateWaveFile16(input,new WdlResamplingSampleProvider(mono,16000));
        }
        var config=new ProcessStartInfo(Path.Combine(Tools,"whisper-cli.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true};
        foreach(var arg in new[]{"-m",Path.Combine(Tools,"model.bin"),"-f",input,"-l","auto","-ml","1","-pp","-sow","-oj","-t","4"})config.ArgumentList.Add(arg);
        using var p=new Process{StartInfo=config};
        p.ErrorDataReceived+=(_,e)=>{
            var m=System.Text.RegularExpressions.Regex.Match(e.Data??"", @"progress\s*=\s*(\d+)%");
            if(m.Success && int.TryParse(m.Groups[1].Value,out int value))report?.Invoke(Math.Clamp(value,0,100));
        };
        p.Start();
        p.BeginErrorReadLine();
        report?.Invoke(0);
        if(!p.WaitForExit(1800000)){p.Kill(true);throw new Exception("Таймаут Whisper");}
        p.WaitForExit();
        if(p.ExitCode!=0)throw new Exception("Whisper завершився з помилкою");
        Parse(File.ReadAllText(input+".json"));
    }
    public static int Suggest(string text) => text.Trim().Trim('.',',','!','?').ToLowerInvariant() switch {
        "любов" or "любовь" or "любви" or "кохання" or "love" or "кровь" or "кров" or "blood" => 3,
        "деньги" or "гроші" or "мозги" or "глаза" or "очі" => 1,
        "money" or "cash" or "heart" or "eyes" or "mind" => 1,
        "серце" or "сердце" or "душа" or "голова" => 1,
        "люди" or "people" or "baby" or "друзі" or "друзья" or "детка" or "хлопці" => 0,
        _ => -1
    };
    public void Parse(string json){
        using var doc=JsonDocument.Parse(json);
        var list=new List<Cue>();
        foreach(var seg in doc.RootElement.GetProperty("transcription").EnumerateArray()){
            var offset=seg.GetProperty("offsets");
            var c=new Cue(offset.GetProperty("from").GetDouble()/1000,offset.GetProperty("to").GetDouble()/1000,seg.GetProperty("text").GetString()!.Trim());
            if(c.Start>=0 && c.End<=Duration && c.End-c.Start is >=.16 and <=.95 && c.Text.Count(char.IsLetter)>=3 && !c.Text.Contains(' ') && !c.Text.StartsWith('['))list.Add(c);
        }
        if(list.Count==0)throw new Exception("Слів не знайдено");
        Words=list;
        Info="Whisper";
    }
    class Signal(float[] data):ISampleProvider{
        int pos;
        public WaveFormat WaveFormat=>WaveFormat.CreateIeeeFloatWaveFormat(Rate,1);
        public int Read(float[] buffer,int offset,int count){
            int n=Math.Min(count,(data.Length-pos)/2);
            for(int i=0;i<n;i++)buffer[offset+i]=(data[pos++]+data[pos++])*.5f;
            return n;
        }
    }

    public static float[] Trim(float[] a){
        int l=Array.FindIndex(a,x=>Math.Abs(x)>.006f),r=Array.FindLastIndex(a,x=>Math.Abs(x)>.006f);
        if(l<0||r-l<800)throw new Exception("Порожній семпл");
        float[] b=new float[(r-l)/2];
        for(int i=0;i<b.Length;i++)b[i]=(a[(l&~1)+2*i]+a[(l&~1)+2*i+1])*.5f;
        return b;
    }
    public static float[] Custom(string path)=>Trim(Read(path,10));
    static float[] Growl(Random rng){
        var a=new float[Rate];
        double phase=0,noise=0;
        for(int i=0;i<a.Length;i++){
            double t=i/(double)Rate;
            phase+=Math.Tau*(65+26*Math.Sin(t*4)+5*Math.Sin(t*46))/Rate;
            noise=.86*noise+.14*(rng.NextDouble()*2-1);
            a[i]=(float)(Math.Sin(Math.PI*Math.Pow(t,.65))*(.65+.25*Math.Sin(54*t))*
                Math.Tanh(1.7*Math.Sin(phase)+Math.Sin(phase*4)+noise*3));
        }
        return a;
    }

    public IEnumerable<(Cue cue,int id)> PlanBackground(List<(Cue cue,int id)> edits,int density,int seed){
        var rng=new Random(seed ^ 317);
        var bag=new List<int>();
        int last=-1;
        double next=0;
        var grid=Beats.Count>0?Beats.Select(b=>b.Start):Enumerable.Range(0,(int)(Duration*2)).Select(i=>i*.5);
        foreach(double time in grid){
            if(time<next)continue;
            if(bag.Count==0){
                bag.AddRange(Enumerable.Range(0,Background.Length).OrderBy(_=>rng.Next()));
                if(bag[0]==last)bag.Reverse();
            }
            int id=bag.FirstOrDefault(k=>time+Background[k].Length/(double)Rate<=Duration &&
                !edits.Any(x=>time<x.cue.End+.18 && time+Background[k].Length/(double)Rate+.18>x.cue.Start),-1);
            if(id<0)continue;
            double end=time+Background[id].Length/(double)Rate;
            yield return (new Cue(time,end,"фон"),id);
            bag.Remove(id);
            last=id;
            next=Math.Max(end+.35,time+(density-.35)*60/Bpm);
        }
    }

    public float[] Mix(List<(Cue cue,int id)> edits,Dictionary<int,float[]> clips,int density,double fx,int seed,double level=1,double ambient=0,Action<int>? report=null){
        var a=(float[])Data.Clone();
        var rng=new Random(seed);
        void Insert(Cue c,float[] clip,bool replace,double volume=0,float pan=0){
            int start=(int)(c.Start*Rate);
            int len=Math.Min(Data.Length/2-start,(int)((c.End-c.Start)*Rate));
            if(len<500||start<0)return;
            double e=0,n=0;
            float peak=0;
            for(int i=0;i<len;i++){
                int k=2*(start+i);
                e+=(Data[k]*Data[k]+Data[k+1]*Data[k+1])*.5;
            }
            foreach(float x in clip){n+=x*x;peak=Math.Max(peak,Math.Abs(x));}
            double rms=Math.Sqrt(e/len);
            double gain=Math.Min(.85/Math.Max(.001,peak),Math.Clamp(rms,.032,.21)/Math.Sqrt(n/clip.Length+1e-8))*(replace?level:volume);
            float bass=0,mid=0;
            for(int i=0;i<len;i++){
                int j=2*(start+i);
                float m=(a[j]+a[j+1])*.5f;
                bass+=.021f*(m-bass);
                mid+=.56f*(m-mid);
                double env=Math.Min(1,Math.Min(i,len-1-i)/440.0);
                double index=i*(double)clip.Length/len;
                int k=(int)index;
                double sound=(clip[k]+(clip[Math.Min(k+1,clip.Length-1)]-clip[k])*(index-k))*gain;
                float duck=replace?(float)(Math.Min(1,level)*Math.Min(1,Math.Min(i/2205.0,(len-1-i)/4410.0))):0;
                float delta=(float)(env*sound-.62*duck*(mid-bass));
                a[j]=a[j]*(1-.22f*duck)+delta*(1-pan);
                a[j+1]=a[j+1]*(1-.22f*duck)+delta*(1+pan);
            }
        }
        int done=0;
        foreach(var (cue,id) in edits){
            Insert(cue,clips[id],true);
            report?.Invoke(30*++done/edits.Count);
        }
        var events=ambient>0?PlanBackground(edits,density,seed).ToList():[];
        done=0;
        foreach(var (cue,id) in events){
            Insert(cue,Background[id],false,ambient,(float)(rng.NextDouble()*.42-.21));
            report?.Invoke(30+30*++done/events.Count);
        }
        if(fx>0){
            for(int i=3;i<Beats.Count;i+=density){
                report?.Invoke(60+15*i/Beats.Count);
                var b=Beats[i];
                if(events.Any(x=>b.Start>x.cue.Start-1 && b.Start<x.cue.End+.15))continue;
                if(edits.Any(x=>b.Start>x.cue.Start-1.15 && b.Start<x.cue.End+.25))continue;
                Insert(b with{End=b.Start+Math.Min(.91,(72+rng.Next(24))/Bpm)},Growl(rng),false,fx);
            }
        }
        for(int i=0;i<a.Length;i++){
            if(i%262144==0)report?.Invoke(75+(int)(25L*i/a.Length));
            float x=a[i];
            if(Math.Abs(x)>.84f)a[i]=Math.Sign(x)*(.84f+.15f*MathF.Tanh((Math.Abs(x)-.84f)/.15f));
        }
        return a;
    }
    public static void Save(string file,float[] a,Action<int>? report=null){
        using var writer=new WaveFileWriter(file,new WaveFormat(Rate,16,2));
        for(int i=0;i<a.Length;i+=65536){
            int n=Math.Min(65536,a.Length-i);
            writer.WriteSamples(a,i,n);
            report?.Invoke((int)(100L*(i+n)/a.Length));
        }
    }
}

