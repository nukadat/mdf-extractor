using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MDFExtractor {
    public sealed class Update {
        public int Percent; public string Status; public string Detail;
        public Update(int percent, string status, string detail = null) { Percent = percent; Status = status; Detail = detail; }
    }
    public sealed class Layout {
        public int Stride, Offset; public long Start, Sectors; public bool Udf;
        public string Description { get { return (Udf ? "UDF" : "ISO 9660 / Joliet") + " ・ " + Stride + " bytes/sector"; } }
    }
    public sealed class Entry {
        public string Path; public long Size; public bool Directory;
    }
    public static class Engine {
        static readonly byte[] Sync = {0,255,255,255,255,255,255,255,255,255,255,0};
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        static void Tell(Action<Update> report, int n, string s, string d = null) { if (report != null) report(new Update(n,s,d)); }
        public static string ResolveInput(string path) {
            path = System.IO.Path.GetFullPath(path.Trim().Trim('"'));
            if (!File.Exists(path)) throw new IOException("入力ファイルが見つかりません。MDFファイルを選び直してください。");
            if (System.IO.Path.GetExtension(path).Equals(".mds",StringComparison.OrdinalIgnoreCase)) {
                path = System.IO.Path.ChangeExtension(path,".mdf");
                if (!File.Exists(path)) throw new IOException("同じフォルダーに、同じ名前の .mdf が必要です。MDSだけでは展開できません。");
            }
            return path;
        }
        static void ReadExact(Stream s, byte[] b, int offset, int length) {
            while (length > 0) { int n=s.Read(b,offset,length); if(n==0) throw new InvalidDataException("イメージが途中で切れています。ファイルのダウンロードが完了しているか確認してください。"); offset+=n;length-=n; }
        }
        static void CheckRange(byte[] b, long pos, int size) {
            if(pos<0 || pos>b.LongLength-size) throw new InvalidDataException("MDSの構造が壊れています。");
        }
        static uint U32(byte[] b, int p) { CheckRange(b,p,4); return BitConverter.ToUInt32(b,p); }
        static ushort U16(byte[] b, int p) { CheckRange(b,p,2); return BitConverter.ToUInt16(b,p); }
        // Independently implemented from the published MDS byte layout; no parser code is copied.
        static Layout Mds(string source, Action<Update> report) {
            if(!System.IO.Path.GetExtension(source).Equals(".mdf",StringComparison.OrdinalIgnoreCase)) return null;
            string path=System.IO.Path.ChangeExtension(source,".mds");
            if(!File.Exists(path)) return null;
            if(new FileInfo(path).Length>8*1024*1024) throw new InvalidDataException("MDSが大きすぎるため読み取れません。");
            byte[] b=File.ReadAllBytes(path); CheckRange(b,0,88);
            if(Encoding.ASCII.GetString(b,0,16)!="MEDIA DESCRIPTOR" || b[16]!=1) throw new InvalidDataException("このMDS形式には対応していません（MDS 1.xのみ対応）。");
            if(U16(b,20)!=1) throw new InvalidDataException("複数セッションのMDFには未対応です。専用のディスクイメージソフトを使用してください。");
            int session=checked((int)U32(b,80)); CheckRange(b,session,24);
            int tracks=checked((int)U32(b,session+20)); int count=b[session+10];
            Layout found=null; int audio=0;
            for(int i=0;i<count;i++) {
                int t=checked(tracks+i*80); CheckRange(b,t,80);
                int point=b[t+4]; if(point<1 || point>99) continue;
                if(b[t]==0xA9) { audio++; continue; }
                if(found!=null) throw new InvalidDataException("複数のデータトラックには未対応です。");
                if(U32(b,t+36)!=0) throw new InvalidDataException("先頭以外のデータトラックには未対応です。");
                if(U32(b,t+48)!=1) throw new InvalidDataException("分割されたMDFには未対応です。MDF・MD0・MD1などを扱えるソフトを使用してください。");
                if(b[t+1]!=0 && b[t+1]!=8) throw new InvalidDataException("未対応のサブチャンネル形式です。");
                found=new Layout { Stride=U16(b,t+16), Start=checked((long)BitConverter.ToUInt64(b,t+40)) };
                uint extra=U32(b,t+12);
                if(U16(b,18)<0x10 && extra!=0) { CheckRange(b,extra,8); found.Sectors=U32(b,checked((int)extra+4)); }
                else if(U16(b,18)>=0x10) found.Sectors=extra;
            }
            if(found==null) throw new InvalidDataException("データトラックがありません。音楽CDの音声抽出には対応していません。");
            Tell(report,1,"MDSの情報を読み取りました",audio>0 ? "音声トラックは含めず、先頭のデータトラックを取り出します。" : "MDS 1.x・単一データトラック");
            return found;
        }
        public static Layout Detect(FileStream file, string source, Action<Update> report, CancellationToken ct) {
            Layout hint=Mds(source,report);
            int[][] types={new[]{2048,0},new[]{2352,16},new[]{2352,24},new[]{2448,16},new[]{2448,24},new[]{2336,8},new[]{2144,0}};
            foreach(int[] type in types) {
                if(hint!=null && type[0]!=hint.Stride) continue;
                long[] starts=hint==null ? new[]{0L,150L*type[0]} : new[]{hint.Start};
                foreach(long start in starts) {
                    ct.ThrowIfCancellationRequested();
                    if(start<0 || start>file.Length-17L*type[0]) continue;
                    bool iso=false,udf=false; long volume=0;
                    byte[] block=new byte[2048];
                    for(int sector=16;sector<32;sector++) {
                        long pos=start+(long)sector*type[0]+type[1]; if(pos>file.Length-2048) break;
                        file.Position=pos; ReadExact(file,block,0,2048);
                        string id=Encoding.ASCII.GetString(block,1,5);
                        if(id=="CD001" && block[0]==1 && block[6]==1 && U16(block,128)==2048) {
                            long be=((long)block[84]<<24)|((long)block[85]<<16)|((long)block[86]<<8)|block[87];
                            if(U32(block,80)==be && be>=18) { iso=true; volume=be; }
                        }
                        if((id=="NSR02" || id=="NSR03") && block[0]==0 && block[6]==1) udf=true;
                    }
                    if(!iso && !udf) continue;
                    long available=(file.Length-start)/type[0];
                    long sectors=hint!=null && hint.Sectors>0 ? hint.Sectors : available;
                    if(sectors>available || volume>sectors) throw new InvalidDataException("MDFのサイズが記録されたディスク容量より小さいため、展開を中止しました。分割ファイルやダウンロード未完了の可能性があります。");
                    if(!udf && iso) sectors=volume;
                    if(sectors<18) continue;
                    if(hint==null && !iso && (file.Length-start)%type[0]!=0) throw new InvalidDataException("セクター途中で終わるイメージです。MDSまたは完全なMDFが必要です。");
                    var l=new Layout { Stride=type[0],Offset=type[1],Start=start,Sectors=sectors,Udf=udf };
                    Tell(report,3,"ディスク形式を確認しました",l.Description+" / "+FormatSize(sectors*2048));
                    if(hint==null && sectors<available) Tell(report,3,"データ領域を取り出します","ディスク末尾の余剰領域・音声トラックは対象外です。");
                    return l;
                }
            }
            throw new InvalidDataException("対応するCD・DVDのデータ領域が見つかりませんでした。\r\n\r\nSQL ServerのMDF、音楽CD、暗号化・特殊形式、分割・破損イメージは展開できません。MDSがある場合はMDFと同じ場所に置いてください。");
        }
        static void ValidateSector(byte[] b,int p,Layout l,long index) {
            if(l.Stride==2352 || l.Stride==2448) {
                // System area may be deliberately blank. Data sectors must carry a valid header.
                if(index<16) return;
                for(int j=0;j<12;j++) if(b[p+j]!=Sync[j]) throw new InvalidDataException("セクター "+index+" の同期情報が不正です。混在形式または破損イメージには対応できません。");
                if(l.Offset==16 && b[p+15]!=1) throw new InvalidDataException("Mode 1以外のセクターが混在しています。");
                if(l.Offset==24) {
                    if(b[p+15]!=2 || (b[p+18]&32)!=0) throw new InvalidDataException("Mode 2 Form 2または音声セクターには対応していません。");
                    for(int j=0;j<4;j++) if(b[p+16+j]!=b[p+20+j]) throw new InvalidDataException("Mode 2のサブヘッダーが破損しています。");
                }
            } else if(l.Stride==2336 && index>=16) {
                if((b[p+2]&32)!=0) throw new InvalidDataException("Mode 2 Form 2には対応していません。");
                for(int j=0;j<4;j++) if(b[p+j]!=b[p+4+j]) throw new InvalidDataException("Mode 2のサブヘッダーが破損しています。");
            }
        }
        public static void Normalize(FileStream input, Layout l, string target, Action<Update> report,CancellationToken ct) {
            input.Position=l.Start;
            const int chunk=256;
            byte[] raw=new byte[l.Stride*chunk], cooked=new byte[2048*chunk];
            int previous=-1;
            using(var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None,1024*1024)) {
                for(long i=0;i<l.Sectors;) {
                    ct.ThrowIfCancellationRequested(); int n=(int)Math.Min(chunk,l.Sectors-i);
                    ReadExact(input,raw,0,n*l.Stride);
                    for(int j=0;j<n;j++) { ValidateSector(raw,j*l.Stride,l,i+j); Buffer.BlockCopy(raw,j*l.Stride+l.Offset,cooked,j*2048,2048); }
                    output.Write(cooked,0,n*2048); i+=n;
                    int percent=(int)(i*50/l.Sectors)+5;
                    if(percent!=previous) { previous=percent; Tell(report,percent,"ISOデータを準備中… "+(i*100/l.Sectors)+"%"); }
                }
                output.Flush(true);
            }
        }
        public static string SafeRelative(string name) {
            if(String.IsNullOrWhiteSpace(name) || name.Any(c=>Char.IsControl(c)) || name.IndexOfAny(System.IO.Path.GetInvalidPathChars())>=0 || name.Contains(":")) throw new InvalidDataException("安全でないファイル名が含まれています。");
            string n=name.Replace('/','\\');
            if(System.IO.Path.IsPathRooted(n)) throw new InvalidDataException("絶対パスを含むイメージは展開できません。");
            foreach(string part in n.Split('\\')) {
                if(part.Length==0 || part=="." || part==".." || part.EndsWith(".") || part.EndsWith(" ") || part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars())>=0 || part.Any(c=>Char.IsControl(c))) throw new InvalidDataException("Windowsで安全に保存できないファイル名: "+name);
                string device=part.Split('.')[0].TrimEnd(' ');
                if(Regex.IsMatch(device,@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$",RegexOptions.IgnoreCase)) throw new InvalidDataException("Windowsの予約名を含むファイル: "+name);
            }
            return n;
        }
        static string Quote(string value) {
            // All callers pass file paths or fixed switches; Windows paths cannot contain quotes.
            if(value.Contains("\"") || value.Contains("\r") || value.Contains("\n")) throw new ArgumentException("不正なパスです。");
            return "\""+value.TrimEnd('\\')+"\"";
        }
        static string SevenZip(string args,CancellationToken ct,Action<Update> report,bool progress) {
            string binary=System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"engine","7z.exe");
            if(!File.Exists(binary) || !File.Exists(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(binary),"7z.dll"))) throw new IOException("engineフォルダーがありません。ZIP全体を展開してから起動してください。");
            var info=new ProcessStartInfo(binary,args) {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true,StandardOutputEncoding=Utf8,StandardErrorEncoding=Utf8};
            using(var p=Process.Start(info)) {
                p.StandardInput.Close();
                var output=new StringBuilder(); object gate=new object();
                var reader=Task.Run(()=>{
                    char[] buf=new char[4096]; int n;
                    while((n=p.StandardOutput.Read(buf,0,buf.Length))>0) {
                        string s=new string(buf,0,n);
                        lock(gate) {
                            if(output.Length+n>32*1024*1024) { try{p.Kill();}catch{} throw new InvalidDataException("一覧が大きすぎます（32MB上限）。"); }
                            output.Append(s);
                        }
                        if(progress) { MatchCollection m=Regex.Matches(s,@"(\d{1,3})%"); if(m.Count>0) { int percent=int.Parse(m[m.Count-1].Groups[1].Value); Tell(report,60+Math.Min(100,percent)*38/100,"ファイルを展開中… "+percent+"%"); } }
                    }
                });
                var errors=Task.Run(()=>{
                    char[] b=new char[2048]; int n; var text=new StringBuilder();
                    while((n=p.StandardError.Read(b,0,b.Length))>0) if(text.Length<16384) text.Append(b,0,Math.Min(n,16384-text.Length));
                    return text.ToString();
                });
                using(ct.Register(()=>{try{if(!p.HasExited)p.Kill();}catch{}})) {
                    p.WaitForExit();
                    try { Task.WaitAll(reader,errors); } catch(AggregateException ex) { ct.ThrowIfCancellationRequested();throw ex.GetBaseException(); }
                    ct.ThrowIfCancellationRequested();
                    if(p.ExitCode!=0) {
                        string log=errors.Result+"\r\n"+output.ToString(); if(log.Length>2400) log=log.Substring(log.Length-2400);
                        throw new InvalidDataException("展開エンジンがエラーを返しました（コード "+p.ExitCode+"）。\r\n"+log);
                    }
                    return output.ToString();
                }
            }
        }
        public static List<Entry> ParseListing(string listing) {
            int marker=listing.IndexOf("----------",StringComparison.Ordinal);
            if(marker<0) throw new InvalidDataException("ファイル一覧を取得できませんでした。");
            string header=listing.Substring(0,marker);
            if(!Regex.IsMatch(header,@"(?m)^Type = (Iso|Udf)\r?$")) throw new InvalidDataException("CD・DVD以外のファイル形式が検出されました。");
            string body=listing.Substring(marker+10).Replace("\r","").Trim('\n');
            var entries=new List<Entry>(); var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(string part in Regex.Split(body,@"\n\n+")) {
                var fields=new Dictionary<string,string>(StringComparer.Ordinal);
                foreach(string line in part.Split('\n')) {
                    int i=line.IndexOf(" = ",StringComparison.Ordinal); if(i<0) {if(line.Length!=0)throw new InvalidDataException("不正な一覧情報です。");continue;}
                    string key=line.Substring(0,i); if(fields.ContainsKey(key)) throw new InvalidDataException("重複した一覧情報です。"); fields.Add(key,line.Substring(i+3));
                }
                if(!fields.ContainsKey("Path")) continue;
                foreach(string k in new[]{"Symbolic Link","Hard Link","Link"}) if(fields.ContainsKey(k) && fields[k].Length>0) throw new InvalidDataException("リンクを含むイメージには対応していません。");
                string path=SafeRelative(fields["Path"]);
                if(!names.Add(path)) throw new InvalidDataException("Windowsで同名になるファイルがあります: "+path);
                bool dir=(fields.ContainsKey("Folder") && fields["Folder"]=="+") || (fields.ContainsKey("Attributes") && fields["Attributes"].Contains("D"));
                long size=0;
                if(!dir && (!fields.ContainsKey("Size") || !Int64.TryParse(fields["Size"],out size) || size<0)) throw new InvalidDataException("ファイルのサイズ情報が不正です。");
                entries.Add(new Entry {Path=path,Size=size,Directory=dir});
                if(entries.Count>200000) throw new InvalidDataException("ファイル数が上限（20万件）を超えています。");
            }
            var files=new HashSet<string>(entries.Where(x=>!x.Directory).Select(x=>x.Path),StringComparer.OrdinalIgnoreCase);
            foreach(var e in entries) { string parent=System.IO.Path.GetDirectoryName(e.Path); while(!String.IsNullOrEmpty(parent)) { if(files.Contains(parent))throw new InvalidDataException("ファイルとフォルダーの名前が競合しています。"); parent=System.IO.Path.GetDirectoryName(parent); } }
            return entries;
        }
        static void NoReparse(string path) {
            DirectoryInfo d=new DirectoryInfo(path);
            while(d!=null) { if(d.Exists && (d.Attributes&FileAttributes.ReparsePoint)!=0) throw new IOException("リンクまたはジャンクションを経由する保存先は使用できません。通常のフォルダーを選んでください。"); d=d.Parent; }
        }
        static void Space(string parent,long bytes) {
            string root=System.IO.Path.GetPathRoot(parent);
            if(root.StartsWith("\\\\")) return;
            var drive=new DriveInfo(root); if(drive.IsReady && drive.AvailableFreeSpace<bytes+64L*1024*1024) throw new IOException("保存先の空き容量が不足しています。必要な容量: 約 "+FormatSize(bytes+64L*1024*1024));
            if(drive.IsReady && drive.DriveFormat=="FAT32" && bytes>=UInt32.MaxValue) throw new IOException("4GB以上の処理にはNTFSまたはexFATの保存先を選んでください。");
        }
        static string UniqueName(string parent,string stem,string suffix) {
            if(stem.Length>70) stem=stem.Substring(0,70);
            stem=Regex.Replace(stem,@"[^\p{L}\p{N} _.-]","_").Trim(' ','.'); if(stem.Length==0)stem="disc";
            string stamp=DateTime.Now.ToString("yyyyMMdd_HHmmss");
            for(int i=0;i<1000;i++) { string p=System.IO.Path.Combine(parent,stem+"_"+stamp+(i==0?"":"_"+i)+suffix); if(!File.Exists(p)&&!Directory.Exists(p))return p; }
            throw new IOException("保存先の名前を作成できません。");
        }
        static void DeleteOwnedTree(string root) {
            // Only called for a newly created, unpredictable operation directory.
            foreach(string f in Directory.GetFileSystemEntries(root)) {
                FileAttributes a=File.GetAttributes(f);
                if((a&FileAttributes.Directory)!=0) { if((a&FileAttributes.ReparsePoint)==0) DeleteOwnedTree(f); else Directory.Delete(f); }
                else { if((a&FileAttributes.ReadOnly)!=0)File.SetAttributes(f,a&~FileAttributes.ReadOnly); File.Delete(f); }
            }
            Directory.Delete(root);
        }
        static void VerifyOutput(string root,List<Entry> entries,CancellationToken ct) {
            foreach(var e in entries) {
                ct.ThrowIfCancellationRequested(); string target=System.IO.Path.Combine(root,e.Path);
                if(target.Length>=248) throw new IOException("Windowsで長すぎるパスです。保存先を C:\\Extract など短い場所にしてください。");
                if(e.Directory) { if(!Directory.Exists(target))throw new IOException("展開先フォルダーが不足しています: "+e.Path); }
                else { var f=new FileInfo(target); if(!f.Exists || f.Length!=e.Size)throw new IOException("展開結果のサイズが一致しません: "+e.Path); }
                if((File.GetAttributes(target)&FileAttributes.ReparsePoint)!=0)throw new IOException("展開結果にリンクが含まれています。");
            }
        }
        public static string Run(string requested,string parent,bool isoOnly,Action<Update> report,CancellationToken ct) {
            string source=ResolveInput(requested); parent=System.IO.Path.GetFullPath(parent.Trim().Trim('"'));
            if(!Directory.Exists(parent)) throw new IOException("保存先の親フォルダーがありません。参照ボタンから選んでください。");
            NoReparse(parent);
            string work=null;
            try {
                using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.SequentialScan)) {
                    Tell(report,0,"ファイル形式を確認中…"); Layout layout=Detect(input,source,report,ct);
                    bool needsIso=isoOnly || layout.Stride!=2048 || layout.Start!=0;
                    Space(parent,needsIso?layout.Sectors*2048:0);
                    work=System.IO.Path.Combine(parent,".mdf-work-"+Guid.NewGuid().ToString("N"));
                    if(Directory.Exists(work)||File.Exists(work)) throw new IOException("一時フォルダーの作成に失敗しました。");
                    Directory.CreateDirectory(work); string prepared=source;
                    if(needsIso) {prepared=System.IO.Path.Combine(work,"normalized.iso");Normalize(input,layout,prepared,report,ct);}
                    ct.ThrowIfCancellationRequested();
                    string final;
                    if(isoOnly) {
                        // Verify that the converted filesystem can be parsed before publishing it.
                        Tell(report,58,"変換結果を確認中…");
                        ParseListing(SevenZip("l -slt -sccUTF-8 -bd -t"+(layout.Udf?"Udf":"Iso")+" -- "+Quote(prepared),ct,report,false));
                        final=UniqueName(parent,System.IO.Path.GetFileNameWithoutExtension(source),".iso");
                        ct.ThrowIfCancellationRequested(); File.Move(prepared,final);
                    } else {
                        Tell(report,57,"ファイル一覧を確認中…");
                        string type=layout.Udf?"Udf":"Iso";
                        List<Entry> entries=ParseListing(SevenZip("l -slt -sccUTF-8 -bd -t"+type+" -- "+Quote(prepared),ct,report,false));
                        long total=0; foreach(var e in entries)total=checked(total+e.Size);
                        Space(parent,total);
                        string payload=System.IO.Path.Combine(work,"files"); Directory.CreateDirectory(payload);
                        foreach(var e in entries) if(System.IO.Path.Combine(payload,e.Path).Length>=248)throw new IOException("ファイルのパスが長すぎます。保存先をドライブ直下の短いフォルダーに変更してください。");
                        Tell(report,60,"ファイルを展開中…",entries.Count+" 件 / "+FormatSize(total));
                        SevenZip("x -t"+type+" -y -aos -sccUTF-8 -bb0 -bsp1 -o"+Quote(payload)+" -- "+Quote(prepared),ct,report,true);
                        VerifyOutput(payload,entries,ct);
                        final=UniqueName(parent,System.IO.Path.GetFileNameWithoutExtension(source),"_files");
                        ct.ThrowIfCancellationRequested(); Directory.Move(payload,final);
                    }
                    Tell(report,100,"完了しました",final); return final;
                }
            } finally {
                if(work!=null && Directory.Exists(work)) {
                    try { DeleteOwnedTree(work); }
                    catch(Exception ex) { Tell(report,-1,"一時ファイルが残っています",work+"\r\n"+ex.Message); }
                }
            }
        }
        public static string FormatSize(long bytes) { if(bytes>=1073741824)return (bytes/1073741824.0).ToString("0.00")+" GB"; if(bytes>=1048576)return (bytes/1048576.0).ToString("0.0")+" MB";return (bytes/1024.0).ToString("0.0")+" KB"; }
    }

    public sealed class MainWindow : Form {
        TextBox input=new TextBox(), output=new TextBox(), log=new TextBox();
        ComboBox mode=new ComboBox(); Button start=new Button(), cancel=new Button(), open=new Button(), chooseInput=new Button(),chooseOutput=new Button();
        Label status=new Label(),drop=new Label(); ProgressBar progress=new ProgressBar();
        CancellationTokenSource cancellation; bool busy, closeAfter; string result;
        readonly Color Ink=Color.FromArgb(26,36,58), Blue=Color.FromArgb(40,93,220), Muted=Color.FromArgb(94,107,128);
        public MainWindow(string initial) {
            Text="MDF Extractor — ディスクイメージ展開"; ClientSize=new Size(820,690); MinimumSize=new Size(720,680);
            StartPosition=FormStartPosition.CenterScreen; Font=new Font("Yu Gothic UI",10); BackColor=Color.FromArgb(245,247,252); ForeColor=Ink;
            AutoScaleMode=AutoScaleMode.Dpi; Icon=SystemIcons.Application;
            var grid=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(28,20,28,20),ColumnCount=3,RowCount=13};
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,94));grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,112));
            int[] heights={50,30,78,22,46,46,52,32,24,36,0,60,25};
            for(int i=0;i<heights.Length;i++)grid.RowStyles.Add(heights[i]==0?new RowStyle(SizeType.Percent,100):new RowStyle(SizeType.Absolute,heights[i]));
            var title=new Label {Text="MDF Extractor",Font=new Font("Yu Gothic UI",25,FontStyle.Bold),Dock=DockStyle.Fill,ForeColor=Ink}; AddWide(grid,title,0);
            AddWide(grid,new Label {Text="ディスクイメージの中身を、いつものフォルダーへ。",Dock=DockStyle.Fill,ForeColor=Muted},1);
            drop.Text="ここに MDF / MDS / ISO をドロップ\r\nまたは下の「ファイル選択」から開く"; drop.TextAlign=ContentAlignment.MiddleCenter;drop.Dock=DockStyle.Fill;drop.BackColor=Color.FromArgb(232,239,255);drop.ForeColor=Blue;drop.Cursor=Cursors.Hand;
            drop.Click+=(s,e)=>PickInput(); AddWide(grid,drop,2);
            input.Dock=DockStyle.Fill;input.Margin=new Padding(0,7,10,0);input.AccessibleName="入力ファイル";
            output.Dock=DockStyle.Fill;output.Margin=input.Margin;output.AccessibleName="保存先の親フォルダー";
            StyleButton(chooseInput,"ファイル選択",false);chooseInput.Click+=(s,e)=>PickInput();
            StyleButton(chooseOutput,"保存先選択",false);chooseOutput.Click+=(s,e)=>{using(var d=new FolderBrowserDialog {Description="結果を保存する親フォルダーを選択",SelectedPath=output.Text})if(d.ShowDialog(this)==DialogResult.OK)output.Text=d.SelectedPath;};
            AddField(grid,"入力ファイル",input,chooseInput,4); AddField(grid,"保存先",output,chooseOutput,5);
            mode.DropDownStyle=ComboBoxStyle.DropDownList;mode.Items.AddRange(new object[]{"中のファイルを取り出す","ISOファイルとして保存"});mode.SelectedIndex=0;mode.Dock=DockStyle.Fill;mode.Margin=new Padding(0,7,10,0);
            grid.Controls.Add(FieldLabel("処理内容"),0,6);grid.Controls.Add(mode,1,6);grid.SetColumnSpan(mode,2);
            AddWide(grid,new Label {Text="保存先に新しいフォルダー／ISOを作成します。元のファイルは変更しません。",Dock=DockStyle.Fill,ForeColor=Muted,Font=new Font("Yu Gothic UI",9)},7);
            progress.Dock=DockStyle.Fill;progress.Style=ProgressBarStyle.Continuous;progress.Margin=new Padding(0,3,0,3);AddWide(grid,progress,8);
            status.Text="ファイルを選ぶと準備完了です";status.Dock=DockStyle.Fill;status.TextAlign=ContentAlignment.MiddleLeft;status.ForeColor=Muted;AddWide(grid,status,9);
            log.Multiline=true;log.ReadOnly=true;log.ScrollBars=ScrollBars.Vertical;log.Dock=DockStyle.Fill;log.BackColor=Color.White;log.BorderStyle=BorderStyle.FixedSingle;log.Font=new Font("Yu Gothic UI",9);log.AccessibleName="処理ログ";AddWide(grid,log,10);
            var actions=new FlowLayoutPanel {Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,Padding=new Padding(0,13,0,0)};
            StyleButton(start,"展開する",true);start.Width=145;start.Click+=async(s,e)=>await BeginWork();
            StyleButton(cancel,"中止",false);cancel.Enabled=false;cancel.Click+=(s,e)=>CancelWork();
            StyleButton(open,"保存先を開く",false);open.Width=145;open.Enabled=false;open.Click+=(s,e)=>{try{if(result!=null)Process.Start(new ProcessStartInfo(Directory.Exists(result)?result:Path.GetDirectoryName(result)){UseShellExecute=true});}catch(Exception ex){MessageBox.Show(this,ex.Message);}};
            actions.Controls.AddRange(new Control[]{start,cancel,open});AddWide(grid,actions,11);
            AddWide(grid,new Label {Text="Windows 64-bit  •  オフライン動作  •  MDF / MDS / ISO  •  v1.0",Dock=DockStyle.Fill,ForeColor=Muted,Font=new Font("Yu Gothic UI",8)},12);
            Controls.Add(grid);mode.SelectedIndexChanged+=(s,e)=>start.Text=mode.SelectedIndex==0?"展開する":"ISOに変換";
            foreach(Control c in new Control[]{this,drop,input}) {c.AllowDrop=true;c.DragEnter+=(s,e)=>{e.Effect=!busy&&e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;};c.DragDrop+=(s,e)=>{var files=(string[])e.Data.GetData(DataFormats.FileDrop);if(!busy&&files.Length==1)SelectInput(files[0]);};}
            string downloads=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads");
            output.Text=Directory.Exists(downloads)?downloads:Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if(!String.IsNullOrEmpty(initial))SelectInput(initial);
            FormClosing+=(s,e)=>{if(busy){e.Cancel=true;closeAfter=true;CancelWork();}};
        }
        void AddWide(TableLayoutPanel g,Control c,int row){g.Controls.Add(c,0,row);g.SetColumnSpan(c,3);}
        Label FieldLabel(string text){return new Label{Text=text,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft};}
        void AddField(TableLayoutPanel g,string name,Control field,Control button,int row){g.Controls.Add(FieldLabel(name),0,row);g.Controls.Add(field,1,row);g.Controls.Add(button,2,row);}
        void StyleButton(Button b,string text,bool primary){b.Text=text;b.Size=new Size(110,36);b.Margin=new Padding(4,3,0,0);b.FlatStyle=FlatStyle.Flat;b.FlatAppearance.BorderColor=primary?Blue:Color.FromArgb(207,215,228);b.BackColor=primary?Blue:Color.White;b.ForeColor=primary?Color.White:Ink;b.Cursor=Cursors.Hand;}
        void PickInput(){if(busy)return;using(var d=new OpenFileDialog{Filter="ディスクイメージ (*.mdf;*.mds;*.iso;*.bin)|*.mdf;*.mds;*.iso;*.bin|すべてのファイル (*.*)|*.*",Title="展開するMDFファイルを選択"})if(d.ShowDialog(this)==DialogResult.OK)SelectInput(d.FileName);}
        void SelectInput(string path){input.Text=path;status.Text=Path.GetFileName(path)+" を選択しました";drop.Text="選択中: "+Path.GetFileName(path)+"\r\n別のファイルをドロップして変更できます";}
        void CancelWork(){if(cancellation!=null){cancellation.Cancel();cancel.Enabled=false;status.Text="中止しています。一時ファイルを片付けています…";}}
        void Log(string text){if(log.TextLength>60000)log.Text=log.Text.Substring(log.TextLength-30000);log.AppendText(DateTime.Now.ToString("HH:mm:ss")+"  "+text+Environment.NewLine);}
        async Task BeginWork(){
            if(busy)return;
            string src=input.Text,parent=output.Text;bool iso=mode.SelectedIndex==1;
            if(String.IsNullOrWhiteSpace(src)){MessageBox.Show(this,"MDFファイルを選んでください。","ファイル未選択",MessageBoxButtons.OK,MessageBoxIcon.Information);return;}
            busy=true;result=null;open.Enabled=false;start.Enabled=false;cancel.Enabled=true;input.Enabled=false;output.Enabled=false;chooseInput.Enabled=false;chooseOutput.Enabled=false;mode.Enabled=false;progress.Value=0;log.Clear();
            cancellation=new CancellationTokenSource();
            var updates=new Progress<Update>(u=>{if(u.Percent>=0)progress.Value=Math.Max(0,Math.Min(100,u.Percent));if(!cancellation.IsCancellationRequested)status.Text=u.Status;if(u.Detail!=null)Log(u.Status+"\r\n"+u.Detail);});
            try {result=await Task.Run(()=>Engine.Run(src,parent,iso,u=>((IProgress<Update>)updates).Report(u),cancellation.Token));progress.Value=100;status.Text="完了しました。「保存先を開く」で確認できます。";open.Enabled=true;}
            catch(OperationCanceledException){status.Text="中止しました。";Log("処理を中止しました。");}
            catch(Exception ex){status.Text="処理できませんでした。下のログを確認してください。";Log(ex.Message);MessageBox.Show(this,ex.Message,"MDF Extractor",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
            finally{busy=false;start.Enabled=true;cancel.Enabled=false;input.Enabled=true;output.Enabled=true;chooseInput.Enabled=true;chooseOutput.Enabled=true;mode.Enabled=true;cancellation.Dispose();if(closeAfter)Close();}
        }
    }
    static class Program {
        [STAThread] static int Main(string[] args) {
            if(args.Length>0 && args[0]=="--cli") {
                try {
                    if(args.Length<4 || (args[1]!="extract" && args[1]!="iso"))throw new ArgumentException("Usage: MDFExtractor.exe --cli extract|iso INPUT OUTPUT_DIRECTORY [LOG_FILE]");
                    var lines=new List<string>();
                    try {string result=Engine.Run(args[2],args[3],args[1]=="iso",u=>{lock(lines)lines.Add(u.Percent+" "+u.Status+(u.Detail==null?"":" | "+u.Detail));},CancellationToken.None);lines.Add("RESULT="+result);}
                    catch(Exception ex){lines.Add("ERROR="+ex.Message);throw;}
                    finally{if(args.Length>4)File.WriteAllLines(args[4],lines,new UTF8Encoding(false));}
                    return 0;
                }catch{return 1;}
            }
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Application.Run(new MainWindow(args.Length>0?args[0]:null));return 0;
        }
    }
}
