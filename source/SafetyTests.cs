using System;
using System.IO;
using System.Threading;
using MDFExtractor;
class SafetyTests {
 static int tests;
 static void Reject(Action action){try{action();}catch(InvalidDataException){tests++;return;}throw new Exception("Expected rejection");}
 static void Main(string[] args){
   foreach(string p in new[]{"../escape","/absolute","C:\\absolute","\\\\host\\share","dir\\..\\escape","x:stream","CON.txt","NUL","LPT1.log","a. ","a\\\\b","a\nfile"})Reject(()=>Engine.SafeRelative(p));
   string h="Type = Iso\r\n----------\r\n";
   Reject(()=>Engine.ParseListing(h+"Path = ../escape\r\nSize = 4\r\n"));
   Reject(()=>Engine.ParseListing(h+"Path = a.txt\r\nSize = 4\r\n\r\nPath = A.TXT\r\nSize = 4\r\n"));
   Reject(()=>Engine.ParseListing(h+"Path = a.txt\r\nSize = 4\r\nSymbolic Link = target\r\n"));
   Reject(()=>Engine.ParseListing(h+"Path = a\r\nSize = 4\r\n\r\nPath = a/b\r\nSize = 4\r\n"));
   Reject(()=>Engine.ParseListing("Type = zip\r\n----------\r\nPath = a\r\nSize = 4\r\n"));
   var cancel=new CancellationTokenSource(); bool seen=false;
   try{Engine.Run(args[0],args[1],true,u=>{if(u.Percent>=5)cancel.Cancel();},cancel.Token);}catch(OperationCanceledException){seen=true;tests++;}
   if(!seen || Directory.GetDirectories(args[1],".mdf-work-*").Length!=0)throw new Exception("Cancel failed to clean up");
   Console.WriteLine("PASS: "+tests+" safety/cancellation checks");
 }
}
