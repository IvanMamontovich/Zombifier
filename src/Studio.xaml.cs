using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.IO;
using Microsoft.Win32;
using NAudio.Wave;
using Path=System.IO.Path;

namespace Zombifier;
public partial class Studio:Window{
    readonly string dir=Directory.CreateTempSubdirectory("Zombifier").FullName;
    readonly List<(Cue cue,int id)> edits=[];
    readonly Dictionary<int,float[]> clips=[];
    readonly Line cursor=new(){Stroke=Brushes.White,StrokeThickness=2};
    Remix? song;
    float[]? mix;
    int seed;
    string source="";
    WaveOutEvent? player;
    double position,offset;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(50)};
    bool working;
    [STAThread] public static int Main(string[] args){
        if(args.Length>0 && args[0]=="--test"){
            try{Test(args[1]);return 0;}catch(Exception e){File.WriteAllText("failure.log",e.ToString());return 1;}
        }
        return new Application().Run(new Studio());
    }
    public Studio(){
        InitializeComponent();
        using(var image=typeof(Studio).Assembly.GetManifestResourceStream("loading-image")!){
            Shark.Source=System.Windows.Media.Imaging.BitmapFrame.Create(image,
                System.Windows.Media.Imaging.BitmapCreateOptions.None,System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        }
        for(int i=0;i<Remix.Names.Length;i++){
            clips[i]=Remix.Recording(i);
            Choice.Items.Add(Path.GetFileNameWithoutExtension(Remix.Names[i])[3..]);
        }
        Choice.SelectedIndex=0;
        Choice.SelectionChanged+=(_,_)=>Fit();
        AI.IsEnabled=Remix.Ready; AI.IsChecked=Remix.Ready;
        Hint.Text=Remix.Ready?"Пошук слів може зайняти кілька хвилин.":"Для розпізнавання слів запусти Install-Whisper.cmd і перезапусти програму.";
        timer.Tick+=(_,_)=>{
            if(player==null)return;
            if(player.PlaybackState==PlaybackState.Stopped){Reset();return;}
            position=offset+player.GetPosition()/(44100.0*8);
            DrawTime();
        };
        Closing+=(_,e)=>{if(working)e.Cancel=true;};
        Closed+=(_,_)=>{Release();try{Directory.Delete(dir,true);}catch(IOException){}};
    }
    int percent;
    string phase="";
    Action<int> Range(string label,int start,int end){
        phase=label;
        Interlocked.Exchange(ref percent,start);
        return value=>Interlocked.Exchange(ref percent,start+(end-start)*value/100);
    }
    void ShowProgress(TimeSpan elapsed){
        int value=Volatile.Read(ref percent);
        Stage.Text=phase;
        Percent.Text=$"{value}%";
        Busy.Value=value;
        Elapsed.Text=elapsed.ToString(@"hh\:mm\:ss");
    }
    async Task Work(string message,Func<Task> run){
        if(working)return;
        working=true;Root.IsEnabled=false;Status.Text=message;
        Range(message,0,0);
        var watch=System.Diagnostics.Stopwatch.StartNew();
        var refresh=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(100)};
        refresh.Tick+=(_,_)=>{
            if(watch.ElapsedMilliseconds<180)return;
            Loading.Visibility=Visibility.Visible;
            ShowProgress(watch.Elapsed);
        };
        refresh.Start();
        try{
            await run();
            if(Loading.IsVisible){
                refresh.Stop();
                Range("Готово",100,100);
                ShowProgress(watch.Elapsed);
                await Task.Delay(260);
            }
        }
        catch(Exception ex){Status.Text=ex.Message;}
        finally{refresh.Stop();working=false;Root.IsEnabled=true;Loading.Visibility=Visibility.Collapsed;}
    }
    string? Pick(){
        var d=new OpenFileDialog{Filter="Аудіо|*.wav;*.mp3;*.m4a;*.wma;*.aac;*.flac"};
        return d.ShowDialog()==true?d.FileName:null;
    }
    async void Open(object sender,RoutedEventArgs e){if(Pick() is string f)await Load(f);}
    async void Dropped(object sender,DragEventArgs e){
        if(e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length>0)await Load(files[0]);
    }
    Task Load(string file)=>Work("Аналізую ритм і вокал…",async ()=>{
        Reset();
        bool ai=AI.IsChecked==true;
        var analyze=Range("Читаю трек і визначаю ритм…",0,ai?15:96);
        var track=await Task.Run(()=>new Remix(file,analyze));
        if(ai){
            Status.Text="Whisper розпізнає слова…";
            var speech=Range("Whisper розпізнає слова…",15,97);
            try{await Task.Run(()=>track.Transcribe(dir,speech));}
            catch(Exception ex){track.Info="Без розпізнавання · "+ex.Message;}
        }
        Range("Розставляю репліки…",98,99);
        song=track;source=file;mix=null;
        TitleBar.Text=$"{Path.GetFileName(file)}     /     ≈ {song.Bpm:F0} BPM";
        Editor.IsEnabled=Transport.IsEnabled=Export.IsEnabled=true;
        Randomize();
    });
    void Randomize(){
        edits.Clear();seed=Random.Shared.Next();
        var rng=new Random(seed);
        var bag=new List<int>();
        var track=song!;
        int count=Math.Max(1,(int)Math.Round(track.Duration/14));
        double span=track.Duration/count;
        for(int i=0;i<count;i++){
            double begin=i*span, end=begin+span;
            if(bag.Count==0)bag.AddRange(Enumerable.Range(0,Remix.Names.Length).OrderBy(_=>rng.Next()));
            var word=track.Words.Where(c=>c.Start>=begin && c.Start<=end-3.4 && Remix.Suggest(c.Text)>=0)
                .OrderBy(_=>rng.Next()).FirstOrDefault();
            int id=word==null?-1:Remix.Suggest(word.Text);
            if(!bag.Contains(id))id=bag.First(k=>clips[k].Length/44100.0<span);
            bag.Remove(id);
            double length=clips[id].Length/44100.0;
            double target=begin+(span-length)*(.24+.52*rng.NextDouble());
            var beat=track.Beats.Where(b=>b.Start>=begin && b.Start<=end-length)
                .MinBy(b=>Math.Abs(b.Start-target));
            double start=word?.Start??beat?.Start??target;
            edits.Add((new Cue(start,start+length,word?.Text??"у біт"),id));
        }
        Refresh();
    }
    void Shuffle(object s,RoutedEventArgs e)=>Randomize();
    void Clear(object s,RoutedEventArgs e){edits.Clear();Refresh();}
    void Refresh(){
        Dirty(this,new RoutedEventArgs());
        Rows.Items.Clear();edits.Sort((a,b)=>a.cue.Start.CompareTo(b.cue.Start));
        foreach(var (c,id) in edits)Rows.Items.Add($" {c.Start,7:F2} – {c.End,7:F2}   {c.Text}  →  {Choice.Items[id]} ");
        Status.Text=$"{song!.Info}  ·  Замін {edits.Count}. Клік на хвилі задає початок.";
        Draw();
    }
    void Dirty(object s,RoutedEventArgs e){mix=null;Release();}
    void SelectRow(object s,RoutedEventArgs e){
        if(Rows.SelectedIndex<0)return;
        var (c,id)=edits[Rows.SelectedIndex];
        Choice.SelectedIndex=id;SetRange(c.Start,c.End);
        Jump(Math.Max(0,c.Start-.7));
    }
    void Fit(){
        if(clips.TryGetValue(Choice.SelectedIndex,out var clip) && double.TryParse(From.Text.Replace(',','.'),System.Globalization.CultureInfo.InvariantCulture,out double t))
            Until.Text=$"{t+clip.Length/44100.0:F3}";
    }
    void SetRange(double start,double end){From.Text=$"{start:F3}";Until.Text=$"{end:F3}";}
    void Add(object s,RoutedEventArgs e)=>Change(-1);
    void Update(object s,RoutedEventArgs e){if(Rows.SelectedIndex>=0)Change(Rows.SelectedIndex);}
    void Change(int index){
        static double Num(string x)=>double.TryParse(x.Replace(',','.'),System.Globalization.CultureInfo.InvariantCulture,out double v)?v:-1;
        double a=Num(From.Text),b=Num(Until.Text);
        if(!(a>=0&&b<=song!.Duration&&b-a>=.08&&b-a<=10)){Status.Text="Вкажи відрізок 0,08–10 с у межах пісні.";return;}
        if(edits.Where((x,i)=>i!=index).Any(x=>a<x.cue.End&&b>x.cue.Start)){Status.Text="Заміни перетинаються.";return;}
        if(index>=0)edits.RemoveAt(index);
        edits.Add((new Cue(a,b,"вручну"),Choice.SelectedIndex));Refresh();Jump(Math.Max(0,a-.7));
    }
    void Remove(object s,RoutedEventArgs e){if(Rows.SelectedIndex>=0){edits.RemoveAt(Rows.SelectedIndex);Refresh();}}
    void Sample(object s,RoutedEventArgs e){
        if(Pick() is not string f)return;
        try{
            var clip=Remix.Custom(f);
            int i=Choice.Items.Add(Path.GetFileName(f));clips[i]=clip;Choice.SelectedIndex=i;
            Status.Text="Семпл вибрано. Натисни «Змінити» або «Додати».";
        }catch(Exception ex){Status.Text=ex.Message;}
    }
    void Seek(object s,System.Windows.Input.MouseButtonEventArgs e){
        if(song==null||working)return;
        Jump(e.GetPosition(Wave).X/Wave.ActualWidth*song.Duration);
        SetRange(position,Math.Min(position+.4,song.Duration));Fit();
    }
    void ResizeWave(object s,SizeChangedEventArgs e)=>Draw();
    void Draw(){
        if(song==null)return;
        Wave.Children.Clear();
        double width=Wave.ActualWidth;
        var bars=new StreamGeometry();
        using(var g=bars.Open()){
            for(int x=0;x<width;x+=3){
                float peak=0;
                for(int j=(int)(x/width*song.Data.Length);j<Math.Min(song.Data.Length,(x+3)/width*song.Data.Length);j+=23)peak=Math.Max(peak,Math.Abs(song.Data[j]));
                double h=Math.Clamp(peak*44,1,46);
                g.BeginFigure(new Point(x,47-h),false,false);g.LineTo(new Point(x,47+h),true,false);
            }
        }
        Wave.Children.Add(new System.Windows.Shapes.Path{Data=bars,Stroke=Brushes.YellowGreen,StrokeThickness=2});
        foreach(var (c,_) in edits){
            var r=new Rectangle{Height=94,Width=Math.Max(3,width*(c.End-c.Start)/song.Duration),Fill=Brushes.Coral};
            System.Windows.Controls.Canvas.SetLeft(r,width*c.Start/song.Duration);Wave.Children.Add(r);
        }
        Wave.Children.Add(cursor);DrawTime();
    }
    void DrawTime(){
        if(song==null)return;
        cursor.X1=cursor.X2=Wave.ActualWidth*position/song.Duration;cursor.Y2=94;
        Clock.Text=$"{TimeSpan.FromSeconds(position):mm\\:ss\\.f} / {TimeSpan.FromSeconds(song.Duration):mm\\:ss}";
    }
    void Release(){timer.Stop();player?.Dispose();player=null;}
    void Jump(double time){Release();position=time;DrawTime();}
    void Reset()=>Jump(0);
    void Pause(object s,RoutedEventArgs e)=>Release();
    void Stop(object s,RoutedEventArgs e)=>Reset();
    async Task<float[]> Render(int end=99){
        if(mix!=null)return mix;
        double ambient=Ambient.Value/100; double level=Level.Value/100; double fx=Fx.Value/100;int density=4<<Interval.SelectedIndex;
        var report=Range("Міксую репліки й фон…",0,end);
        return mix=await Task.Run(()=>{

            return song!.Mix(edits,clips,density,fx,seed,level,ambient,report);
        });
    }
    async void PlayDry(object s,RoutedEventArgs e)=>await Play(false);
    async void PlayMix(object s,RoutedEventArgs e)=>await Play(true);
    Task Play(bool wet)=>Work("Готую звук…",async ()=>{
        Release();
        var data=wet?await Render():song!.Data;
        if(position>=song!.Duration-.01)position=0;
        offset=position;
        player=new WaveOutEvent{DesiredLatency=120};
        player.Init(new Preview(data,(int)(position*44100)*2));
        player.Play();timer.Start();Status.Text=wet?"Мікс  ·  помаранчеві мітки показують заміни":"Оригінал";
    });
    class Preview(float[] data,int pos):IWaveProvider{
        public WaveFormat WaveFormat=>WaveFormat.CreateIeeeFloatWaveFormat(44100,2);
        public int Read(byte[] buffer,int offset,int count){
            int n=Math.Min(count/4,data.Length-pos);
            Buffer.BlockCopy(data,pos*4,buffer,offset,n*4);pos+=n;return n*4;
        }
    }
    async void Save(object s,RoutedEventArgs e){
        var d=new SaveFileDialog{Filter="WAV|*.wav",FileName=Path.GetFileNameWithoutExtension(source)+" - Zombified.wav"};
        if(d.ShowDialog()!=true)return;
        if(string.Equals(source,d.FileName,StringComparison.OrdinalIgnoreCase)){Status.Text="Вибери іншу назву для міксу.";return;}
        await Work("Зберігаю…",async ()=>{
            int start=mix==null?55:0;
            var a=await Render(55);
            var report=Range("Записую WAV…",start,99);
            await Task.Run(()=>Remix.Save(d.FileName,a,report));Status.Text="Готово · "+d.FileName;
        });
    }
    static void Test(string file){
        var window=new Studio();
        var r=new Remix(file);
        if(Remix.Ready){
            var values=new List<int>();
            try{r.Transcribe(window.dir,values.Add);}catch(Exception ex){File.WriteAllText("speech-error.log",ex.Message);}
            File.WriteAllText("progress.log",string.Join(",",values));
        }
        window.Range("Whisper розпізнає слова…",15,97)(50);
        window.Loading.Visibility=Visibility.Visible;
        window.Root.IsEnabled=false;
        window.ShowProgress(TimeSpan.FromSeconds(42));
        window.Root.Measure(new Size(823,600));
        window.Root.Arrange(new Rect(0,0,823,600));
        window.Root.UpdateLayout();
        var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(823,600,96,96,PixelFormats.Pbgra32);
        bitmap.Render(window.Root);
        var png=new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using(var dest=File.Create("loading.png"))png.Save(dest);
        window.song=r;window.Randomize();
        var sounds=window.clips;
        if(r.Duration>=154 && window.edits.Take(11).Select(x=>x.id).Distinct().Count()!=11)throw new Exception("Repeated sample");
        if(window.edits.Any(x=>x.cue.End>r.Duration || Math.Abs((x.cue.End-x.cue.Start)*44100-sounds[x.id].Length)>1))throw new Exception("Truncated sample");
        if(sounds.Count!=11||window.edits.Count==0)throw new Exception("Missing samples");
        var all=new List<(Cue cue,int id)>();
        double t=0;
        for(int i=0;i<11;i++){
            double end=t+sounds[i].Length/44100.0;
            all.Add((new Cue(t,end,""),i));
            t=end+.08;
        }
        if(t>r.Duration)all.RemoveAll(x=>x.cue.End>r.Duration);
        var full=r.Mix(all,sounds,8,0,42);
        foreach(var edit in all){
            int l=(int)(edit.cue.Start*44100)*2;
            if(full.AsSpan(l,sounds[edit.id].Length*2).SequenceEqual(r.Data.AsSpan(l,sounds[edit.id].Length*2)))throw new Exception("No mix");
        }
        var plan=r.PlanBackground(window.edits,8,42).ToList();
        if(Remix.Background.Length!=12 || Remix.Background.Any(a=>a.Length<1000 || a.All(v=>v==0)))throw new Exception("Invalid background bank");
        if(r.Duration>150 && plan.Select(x=>x.id).Distinct().Count()!=12)throw new Exception("Missing background");
        if(plan.Any(b=>window.edits.Any(x=>x.cue.Start<b.cue.End && b.cue.Start<x.cue.End)))throw new Exception("Overlap");
        var a=r.Mix(window.edits,sounds,8,.1,42,1,.26);
        var dry=r.Mix(window.edits,sounds,8,0,42);
        foreach(var b in plan){
            int pos=(int)(b.cue.Start*44100)*2;
            int samples=(int)((b.cue.End-b.cue.Start)*44100)*2;
            if(a.AsSpan(pos,samples).SequenceEqual(dry.AsSpan(pos,samples)))throw new Exception("Missing effect");
        }
        Remix.Save("test.wav",a);
        var check=new Remix("test.wav");
        if(Math.Abs(check.Duration-r.Duration)>.001||a.Any(x=>!float.IsFinite(x)||Math.Abs(x)>1)||a.SequenceEqual(r.Data))throw new Exception("Invalid output");
        File.WriteAllText("result.txt",$"{r.Duration} s, {r.Beats.Count} beats, {r.Words.Count} candidates, {window.edits.Count} edits, {plan.Count} background sounds, {plan.Select(x=>x.id).Distinct().Count()} distinct");
        r.Parse("{\"transcription\":[{\"text\":\" test\",\"offsets\":{\"from\":100,\"to\":510}}]}");
        if(Remix.Suggest("Love!")!=3||r.Words.Single().Text!="test")throw new Exception();
        window.Close();
    }
}


