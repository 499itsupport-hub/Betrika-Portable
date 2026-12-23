using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

[assembly:System.Reflection.AssemblyVersion("6.3.0.0")]
[assembly:System.Reflection.AssemblyFileVersion("6.3.0.0")]

internal static partial class Fleet {
  static string Endpoint="", ControlServer="", Model="gpt-4.1-mini";
  static string Server(string url,bool vpn){
    if(String.IsNullOrEmpty(url))return "";
    Uri u;
    if(url.Length>512 || !Regex.IsMatch(url,@"\Ahttps://[a-zA-Z0-9.-]+(:[0-9]{1,5})?(/[a-zA-Z0-9_/-]*)?\z") ||
       !Uri.TryCreate(url,UriKind.Absolute,out u)||u.Port<1||(vpn&&u.AbsolutePath!="/"))
      throw new InvalidOperationException("Проверьте HTTPS-адрес в betrika.ini. Для IDN используйте Punycode.");
    return u.AbsoluteUri.TrimEnd('/');
  }
  static void Configure(){
    string file=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"betrika.ini");
    if(!File.Exists(file))return;
    if(new FileInfo(file).Length>4096)throw new InvalidOperationException("betrika.ini exceeds 4 KiB");
    var seen=new HashSet<string>();
    foreach(string row in File.ReadAllLines(file)){
      var line=row.Trim();
      if(line.Length==0||line.StartsWith("#"))continue;
      int k=line.IndexOf('=');
      if(k<1)throw new InvalidOperationException("Ошибка формата betrika.ini");
      string name=line.Substring(0,k).Trim(), value=line.Substring(k+1).Trim();
      if(!seen.Add(name))throw new InvalidOperationException("Повтор параметра betrika.ini");
      if(name=="fleet")Endpoint=Server(value,false);
      else if(name=="headscale")ControlServer=Server(value,true);
      else if(name=="model"&&Regex.IsMatch(value,@"\A[a-zA-Z0-9._-]{1,80}\z"))Model=value;
      else throw new InvalidOperationException("Недопустимый параметр betrika.ini. Сверьте с примером.");
    }
  }
  static string Report(){
    var os=FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory,"kernel32.dll"));
    return "Betrika Portable 6.3 / "+Edition+
      "\r\nWindows build: "+os.FileBuildPart+
      "\r\n64-bit OS: "+Environment.Is64BitOperatingSystem+
      "\r\nOpenSSH Server: "+LocalService("sshd")+
      "\r\nTailscale: "+LocalService("Tailscale")+
      "\r\nTailscale IPv4 assigned: "+(VpnIp()!="");
  }
  const string Prompt="Разбери отчёт Windows. Объясни состояние служб и предложи безопасные проверки на русском. Не делай вывод о доступности сети только по статусу службы.";
  static void ExportReport(){
    string body=Prompt+"\r\n\r\n"+Report();
    Console.WriteLine(body);
    using(var dlg=new System.Windows.Forms.SaveFileDialog()){
      dlg.Title="Сохранить отчёт для ручной загрузки в ChatGPT";
      dlg.FileName="Betrika-report-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".txt";
      dlg.Filter="Text (*.txt)|*.txt";dlg.RestoreDirectory=true;
      if(dlg.ShowDialog()!=System.Windows.Forms.DialogResult.OK)return;
      if(!dlg.FileName.EndsWith(".txt",StringComparison.OrdinalIgnoreCase))throw new IOException();
      using(var stream=new FileStream(dlg.FileName,FileMode.CreateNew,FileAccess.Write))
      using(var w=new StreamWriter(stream,Encoding.UTF8))w.WriteLine(body);
      Console.WriteLine("Готово. Прикрепите TXT к сообщению в ChatGPT. Файл автоматически не отправляется.");
    }
  }
  static string ReadApiKey(){
    Console.Write("OpenAI API key (ввод скрыт, Esc отменяет): ");
    var chars=new char[512];int n=0;
    try{
      while(true){
        var k=Console.ReadKey(true);
        if(k.Key==ConsoleKey.Escape)return "";
        if(k.Key==ConsoleKey.Enter)return new string(chars,0,n);
        if(k.Key==ConsoleKey.Backspace){if(n>0)chars[--n]='\0';continue;}
        if(k.KeyChar>=33&&k.KeyChar<=126&&n<chars.Length)chars[n++]=k.KeyChar;
      }
    }finally{Array.Clear(chars,0,chars.Length);Console.WriteLine();}
  }
  static string Answer(string raw){
    var parser=new JavaScriptSerializer{MaxJsonLength=1048576,RecursionLimit=32};
    var root=parser.DeserializeObject(raw) as Dictionary<string,object>;
    var text=new StringBuilder();object data;
    if(root!=null&&root.TryGetValue("output",out data)&&data is object[]){
      foreach(var item in ((object[])data).OfType<Dictionary<string,object>>()){
        object parts;
        if(Entry(item,"type")!="message"||!item.TryGetValue("content",out parts)||!(parts is object[]))continue;
        foreach(var part in ((object[])parts).OfType<Dictionary<string,object>>())
          if(Entry(part,"type")=="output_text")text.AppendLine(Entry(part,"text"));
      }
    }
    if(text.Length==0)throw new InvalidOperationException("API не вернул текст.");
    return Regex.Replace(text.ToString(),@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F-\x9F]","");
  }
  static void AskGPT(){
    string report=Report();
    Console.WriteLine(Prompt+"\r\n"+report);
    Console.Write("Отправить показанный текст в OpenAI API ("+Model+")? Запрос оплачивается по тарифу API. Введите YES: ");
    if(Console.ReadLine()!="YES")return;
    string key=ReadApiKey();
    if(String.IsNullOrEmpty(key))return;
    if(!Regex.IsMatch(key,@"\Ask-[a-zA-Z0-9_-]{10,509}\z")){Console.WriteLine("Формат ключа не распознан.");return;}
    using(var h=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
    using(var client=new HttpClient(h){Timeout=TimeSpan.FromSeconds(60),MaxResponseContentBufferSize=1048576})
    using(var payload=new StringContent(Json.Serialize(new{model=Model,instructions=Prompt,input=report,store=false,max_output_tokens=900}),Encoding.UTF8,"application/json")){
      client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",key);
      using(var r=client.PostAsync("https://api.openai.com/v1/responses",payload).GetAwaiter().GetResult()){
        if(!r.IsSuccessStatusCode){Console.WriteLine("OpenAI HTTP "+(int)r.StatusCode+" — см. README.");return;}
        Console.WriteLine(Answer(r.Content.ReadAsStringAsync().GetAwaiter().GetResult()));
      }
    }
  }
  static void TestPublic(){
    Assert(Server("https://vpn.example.org/",true)=="https://vpn.example.org");
    foreach(var bad in new[]{"http://example.org","https://u:p@example.org","https://vpn.example.org --bad","https://vpn.example.org/sub"}){
      try{Server(bad,true);throw new Exception("URL accepted");}catch(InvalidOperationException){}
    }
    Assert(Answer("{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}]}").Trim()=="ok");
    Assert(!Report().Contains("100.64."));
    Console.WriteLine("Public configuration and Responses fixture OK");
  }

  static readonly JavaScriptSerializer Json=new JavaScriptSerializer {MaxJsonLength=2048,RecursionLimit=6};
  static readonly Regex Id=new Regex(@"\A[0-9a-f]{32}\z");
  static readonly Regex Code=new Regex(@"\A[0-9]{8}\z");
  static readonly Regex Name=new Regex(@"\A[A-Za-z0-9_.-]{1,63}\z");
  static string GenerateKey() {
    var bytes=new byte[32];
    using(var rng=RandomNumberGenerator.Create())rng.GetBytes(bytes);
    var s=BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
    Array.Clear(bytes,0,bytes.Length);return s;
  }
  static string Entry(Dictionary<string,object> d,string name) { object v; return d!=null&&d.TryGetValue(name,out v)?v as string:null; }
  static string State(Dictionary<string,object> d, bool registration) {
    var state=Entry(d,"state");
    if(state!="pending"&&state!="approved"&&state!="expired"&&state!="revoked")throw new InvalidOperationException("Unexpected state");
    if(registration) {
      if(d.Count!=3||!Id.IsMatch(Entry(d,"id")??"")||!Code.IsMatch(Entry(d,"code")??""))throw new InvalidOperationException("Invalid registration");
    } else if(d.Count!=1)throw new InvalidOperationException("Unexpected response field");
    return state;
  }
  static Dictionary<string,object> Post(HttpClient http,string route,object body) {
     using(var data=new StringContent(Json.Serialize(body),Encoding.UTF8,"application/json"))
     using(var res=http.PostAsync(Endpoint+route,data).GetAwaiter().GetResult()) {
       if((int)res.StatusCode==403)throw new UnauthorizedAccessException("Session expired or revoked");
       if((int)res.StatusCode==429)throw new InvalidOperationException("Registration queue is busy; try again later");
       if(!res.IsSuccessStatusCode)throw new InvalidOperationException("Server returned HTTP "+(int)res.StatusCode);
       var text=res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
       if(text.Length>2048)throw new InvalidOperationException("Unexpected response size");
       return Json.DeserializeObject(text) as Dictionary<string,object>;
     }
  }
  static void Assert(bool b){if(!b)throw new Exception("Test failed");}
  const int MaxFile=10*1024*1024;
  static string SafeLeaf(string name) {
     if(String.IsNullOrEmpty(name)||name.Length>100||name.StartsWith(".")||name.EndsWith(".")||name.EndsWith(" ")||
        name.Any(c=>!Char.IsLetterOrDigit(c)&&" ._()-".IndexOf(c)<0)||
        Regex.IsMatch(name,@"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)",RegexOptions.IgnoreCase))
        throw new InvalidOperationException("Unsafe filename");
     return name;
  }
  static void EnsureLocalDir(string dir) {
     if(!Regex.IsMatch(dir,@"\A[A-Za-z]:\\")||new DriveInfo(Path.GetPathRoot(dir)).DriveType!=DriveType.Fixed)throw new InvalidOperationException("Local fixed drive required");
     for(var d=new DirectoryInfo(dir);d!=null;d=d.Parent)
        if(!d.Exists||(d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Redirected or missing directory");
  }
  static string Hash(byte[] bytes) {using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();}
  static void SendFile(HttpClient http) {
     Console.Write("Enter full path to a local file: ");string path=(Console.ReadLine()??"").Trim().Trim('"');
     if(!Regex.IsMatch(path,@"\A[A-Za-z]:\\")||path.Substring(2).Contains(":"))throw new InvalidOperationException("Choose a regular local file");
     path=Path.GetFullPath(path);var f=new FileInfo(path);
     EnsureLocalDir(f.DirectoryName);
     if(!f.Exists||f.Length>MaxFile||(f.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Choose a regular file up to 10 MiB");
     string name=SafeLeaf(f.Name);
     Console.Write("Send "+name+" ("+f.Length+" bytes) to the approved administrator? Type YES: ");
     if(Console.ReadLine()!="YES"){Console.WriteLine("Cancelled.");return;}
     using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read)) {
        if(stream.Length>MaxFile)throw new InvalidOperationException("File exceeds size limit");
        using(var content=new StreamContent(stream)) {
           content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");content.Headers.ContentLength=stream.Length;content.Headers.Add("X-File-Name",Uri.EscapeDataString(name));
           using(var res=http.PostAsync(Endpoint+"/v1/device/file/upload",content).GetAwaiter().GetResult()) {
              if(!res.IsSuccessStatusCode)throw new InvalidOperationException("Upload HTTP "+(int)res.StatusCode);
              Console.WriteLine("File accepted by server.");
           }
        }
     }
  }
  static Dictionary<string,object> Incoming(HttpClient http) {
     var meta=Post(http,"/v1/device/file/meta",new Dictionary<string,object>());
     object o;if(meta==null||meta.Count!=1||!meta.TryGetValue("file",out o))throw new InvalidOperationException("Invalid file metadata");
     if(o==null)return null;
     var m=o as Dictionary<string,object>;var fid=Entry(m,"id");SafeLeaf(Entry(m,"name"));var expected=Entry(m,"sha256");
     object sizeObj;if(m==null||m.Count!=4||!Id.IsMatch(fid??"")||!Regex.IsMatch(expected??"",@"\A[0-9a-f]{64}\z")||!m.TryGetValue("size",out sizeObj)||!(sizeObj is int))throw new InvalidOperationException("Invalid file metadata");
     int size=(int)sizeObj;if(size<0||size>MaxFile)throw new InvalidOperationException("File exceeds size limit");
     return m;
  }
  static string Notice(Dictionary<string,object> m) {
     return "Incoming: "+m["name"]+" ("+m["size"]+" bytes). Press R to review and confirm.";
  }
  [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
  static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint attributes,IntPtr template);
  static void MarkDownload(string temp){
    byte[] tag=Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
    using(var handle=CreateFileW(temp+":Zone.Identifier",0x40000000,0,IntPtr.Zero,1,128,IntPtr.Zero)){
      if(handle.IsInvalid)throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
      using(var stream=new FileStream(handle,FileAccess.Write)){stream.Write(tag,0,tag.Length);stream.Flush(true);}
    }
  }
  static void ReceiveFile(HttpClient http) {
     var m=Incoming(http);
     if(m==null){Console.WriteLine("No incoming file.");return;}
     string name=Entry(m,"name"),fid=Entry(m,"id"),expected=Entry(m,"sha256");
     int size=(int)m["size"];
     string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);EnsureLocalDir(home);
     string down=Path.Combine(home,"Downloads");Directory.CreateDirectory(down);EnsureLocalDir(down);
     string folder=Path.Combine(down,"Betrika-Inbox");
     Console.Write("Save "+name+" ("+size+" bytes) into Downloads\\Betrika-Inbox? Type YES: ");
     if(Console.ReadLine()!="YES"){Console.WriteLine("Cancelled.");return;}
     Directory.CreateDirectory(folder);EnsureLocalDir(folder);
     var dest=Path.Combine(folder,fid+"-"+name);
     if(File.Exists(dest))throw new InvalidOperationException("File already exists; not overwritten");
     byte[] bytes;
     using(var data=new StringContent(Json.Serialize(new {id=fid}),Encoding.UTF8,"application/json"))
     using(var res=http.PostAsync(Endpoint+"/v1/device/file/download",data).GetAwaiter().GetResult()){
        if(!res.IsSuccessStatusCode)throw new InvalidOperationException("Download HTTP "+(int)res.StatusCode);
        bytes=res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
     }
     if(bytes.Length!=size||Hash(bytes)!=expected)throw new InvalidOperationException("File integrity mismatch");
     string temp=Path.Combine(folder,Guid.NewGuid().ToString("N")+".partial");
     try{
        using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){f.Write(bytes,0,bytes.Length);f.Flush(true);}
        MarkDownload(temp);
        File.Move(temp,dest);
     }finally{if(File.Exists(temp))File.Delete(temp);}
     Post(http,"/v1/device/file/ack",new {id=fid});
     Console.WriteLine("Saved (not opened): "+dest);
  }
  static void SendDiagnostics(HttpClient http) {
     Console.Write("Send OS name, version and boot time using the fixed read-only PowerShell diagnostic? Type YES: ");
     if(Console.ReadLine()!="YES"){Console.WriteLine("Cancelled.");return;}
     var ps=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),@"System32\WindowsPowerShell\v1.0\powershell.exe");
     const string diagnostic="Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, @{Name='LastBoot';Expression={$_.LastBootUpTime.ToString('o')}} | ConvertTo-Json -Compress";
     string output;
     using(var p=new Process()){
        p.StartInfo=new ProcessStartInfo(ps,"-NoLogo -NoProfile -NonInteractive -Command \""+diagnostic+"\""){
           UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        if(!p.Start())throw new InvalidOperationException("Could not start diagnostic");
        var stdout=p.StandardOutput.ReadToEndAsync();var stderr=p.StandardError.ReadToEndAsync();
        if(!p.WaitForExit(15000)){p.Kill();throw new InvalidOperationException("Diagnostic timeout");}
        output=stdout.GetAwaiter().GetResult();stderr.GetAwaiter().GetResult();
        if(p.ExitCode!=0||output.Length>4096)throw new InvalidOperationException("PowerShell diagnostic failed");
     }
     var d=Json.DeserializeObject(output) as Dictionary<string,object>;
     string os=Entry(d,"Caption"),ver=Entry(d,"Version"),boot=Entry(d,"LastBoot");
     if(new[]{os,ver,boot}.Any(v=>String.IsNullOrEmpty(v)||v.Length>128))throw new InvalidOperationException("Unexpected diagnostic");
     Post(http,"/v1/device/diagnostic",new {os=os,version=ver,last_boot=boot});
     Console.WriteLine("Read-only PowerShell diagnostic accepted by server.");
  }

  static string LocalService(string id) {
    try {
      using(var svc=new System.ServiceProcess.ServiceController(id))
        return svc.Status.ToString();
    } catch(InvalidOperationException e){
      var error=e.InnerException as System.ComponentModel.Win32Exception;
      if(error!=null && error.NativeErrorCode==1060)return "не установлена";
      return "нет данных";
    } catch(Exception){return "нет данных";}
  }
  static int InstallComponent(){
    var system=Environment.SystemDirectory;
    var start=new ProcessStartInfo(Path.Combine(system,"Dism.exe"),
      "/Online /Add-Capability /CapabilityName:OpenSSH.Server~~~~0.0.1.0 /NoRestart"){
      UseShellExecute=true,Verb="runas",WorkingDirectory=system,WindowStyle=ProcessWindowStyle.Normal};
    using(var p=Process.Start(start)){
      if(p==null)throw new InvalidOperationException("DISM unavailable");
      p.WaitForExit();return p.ExitCode;
    }
  }
  static string OfferSsh(Func<string> status,Func<bool> consent,Func<int> install){
    if(status()!="не установлена")return "Проверка завершена. Установка не запускалась.";
    if(!consent())return "Установка пропущена.";
    try{
      int code=install();
      if(code==3010)return "Windows требуется перезагрузка для завершения установки.";
      if(code!=0)return "Ошибка DISM 0x"+code.ToString("X8")+". Проверьте журнал DISM и доступ к Центру обновления Windows.";
      string after=status();
      if(after=="не установлена"||after=="нет данных")return "DISM завершён, наличие службы пока не подтверждено.";
      return "OpenSSH Server установлен. Состояние sshd: "+after;
    }catch(System.ComponentModel.Win32Exception e){
      return e.NativeErrorCode==1223?"Установка отменена в UAC.":"Ошибка запуска DISM: "+e.NativeErrorCode;
    }catch(InvalidOperationException){return "Не удалось запустить DISM.";}
  }
  static void AskSsh(){
    Console.WriteLine(OfferSsh(()=>LocalService("sshd"),()=>System.Windows.Forms.MessageBox.Show(
      "Установить Microsoft OpenSSH Server на "+Environment.MachineName+"?\r\n\r\nWindows добавит компонент удалённого входа и может открыть входящий порт TCP 22 в брандмауэре. Компонент останется после закрытия программы.\r\n\r\nУстановка не запускает службу и не добавляет ключи. Для передачи файлов установка не требуется.",
      "Betrika 6.3 — установка OpenSSH Server",System.Windows.Forms.MessageBoxButtons.YesNo,
      System.Windows.Forms.MessageBoxIcon.Warning,System.Windows.Forms.MessageBoxDefaultButton.Button2)
      ==System.Windows.Forms.DialogResult.Yes,InstallComponent));
  }
  static void TestSsh(){
    Func<string> missing=()=>"не установлена";
    Func<int> forbidden=()=>{throw new Exception("Unexpected installation");};
    OfferSsh(()=>"Stopped",()=>true,forbidden);
    OfferSsh(()=>"нет данных",()=>true,forbidden);
    OfferSsh(missing,()=>false,forbidden);
    Assert(OfferSsh(missing,()=>true,()=>{throw new System.ComponentModel.Win32Exception(1223);}).Contains("UAC"));
    Assert(OfferSsh(missing,()=>true,()=>3010).Contains("перезагрузка"));
    Assert(OfferSsh(missing,()=>true,()=>5).Contains("0x00000005"));
    Assert(OfferSsh(missing,()=>true,()=>0).Contains("не подтверждено"));
    bool done=false;
    Assert(OfferSsh(()=>done?"Stopped":missing(),()=>true,()=>{done=true;return 0;}).Contains("установлен."));
    Console.WriteLine("8 simulated SSH setup checks passed.");
  }
  static string RequestLocalStart(Func<string> read,Func<bool> confirm,Func<int> start){
    var state=read();
    if(state=="Running")return "Служба уже работает.";
    if(state!="Stopped")return "Запуск недоступен. Состояние службы: "+state;
    if(!confirm())return "Запуск отменён.";
    try {
      int result=start();
      var after=read();
      if(after=="Running")return "Служба запущена. Закрытие Betrika её не остановит.";
      return "Запуск не подтверждён. Состояние службы: "+after+". Код Windows: "+result;
    } catch(System.ComponentModel.Win32Exception e){
      return e.NativeErrorCode==1223?"Запуск отменён в UAC.":"Ошибка Windows: "+e.NativeErrorCode;
    } catch(InvalidOperationException){return "Не удалось проверить запуск службы.";}
  }
  static int StartLocalService(){
    var system=Environment.SystemDirectory;
    var request=new ProcessStartInfo(Path.Combine(system,"sc.exe"),"start sshd"){
      UseShellExecute=true,Verb="runas",WorkingDirectory=system,WindowStyle=ProcessWindowStyle.Normal};
    using(var p=Process.Start(request)){
      if(p==null)throw new InvalidOperationException();
      p.WaitForExit();
      if(p.ExitCode==0){
        using(var service=new System.ServiceProcess.ServiceController("sshd")){
          try{service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running,TimeSpan.FromSeconds(10));}
          catch(System.ServiceProcess.TimeoutException){}
        }
      }
      return p.ExitCode;
    }
  }
  static void LocalStartMenu(){
    string service="sshd";
    Console.WriteLine(RequestLocalStart(()=>LocalService(service),()=>System.Windows.Forms.MessageBox.Show(
      "Запустить службу "+service+" на "+Environment.MachineName+"?\r\n\r\nВозможность удалённого входа зависит от действующих настроек Windows. Служба продолжит работать после выхода из Betrika. Остановить её можно в приложении «Службы» Windows.\r\n\r\nТип запуска, ключи и правила брандмауэра не изменятся.",
      "Betrika 6.3 — запустить "+service,System.Windows.Forms.MessageBoxButtons.YesNo,
      System.Windows.Forms.MessageBoxIcon.Warning,System.Windows.Forms.MessageBoxDefaultButton.Button2)
      ==System.Windows.Forms.DialogResult.Yes,StartLocalService));
  }
  static void TestLocalStart(){
    Func<int> blocked=()=>{throw new Exception("Unexpected service start");};
    foreach(var state in new[]{"Running","StartPending","не установлена","нет данных"})
      RequestLocalStart(()=>state,()=>{throw new Exception("Unexpected prompt");},blocked);
    RequestLocalStart(()=>"Stopped",()=>false,blocked);
    Assert(RequestLocalStart(()=>"Stopped",()=>true,()=>{throw new System.ComponentModel.Win32Exception(1223);}).Contains("UAC"));
    Assert(RequestLocalStart(()=>"Stopped",()=>true,()=>1058).Contains("1058"));
    Assert(RequestLocalStart(()=>"Stopped",()=>true,()=>0).Contains("не подтверждён"));
    int calls=0;
    Assert(RequestLocalStart(()=>calls==0?"Stopped":"Running",()=>true,()=>{calls++;return 0;}).Contains("запущена")&&calls==1);
    Console.WriteLine("9 simulated service start checks passed.");
  }
  const string Edition="GUI";
  const string InstallLabel="[T] Открыть загрузку Tailscale на сайте производителя";
  const string DownloadPage="https://tailscale.com/download/windows";
  static void ShowInstaller(){
    if(System.Windows.Forms.MessageBox.Show("Открыть официальный сайт Tailscale в браузере? Установщик нужно скачать и запустить самостоятельно.",
      "Betrika 6.3",System.Windows.Forms.MessageBoxButtons.YesNo,System.Windows.Forms.MessageBoxIcon.Question,
      System.Windows.Forms.MessageBoxDefaultButton.Button2)!=System.Windows.Forms.DialogResult.Yes)return;
    Process.Start(new ProcessStartInfo(DownloadPage){UseShellExecute=true});
  }

  static void TestPackage(){
    Assert(typeof(Fleet).Assembly.GetManifestResourceStream("TailscaleSetup")==null);
    Assert(new Uri(DownloadPage).Host=="tailscale.com");
    Console.WriteLine("GUI distribution checks passed.");

  }


  static ProcessStartInfo LoginInfo(){
    string root=Environment.GetEnvironmentVariable("ProgramW6432")??Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    return new ProcessStartInfo(Path.Combine(root,@"Tailscale\tailscale.exe"),
      "login --login-server="+ControlServer+" --accept-dns=false --accept-routes=false --shields-up --timeout=5m"){UseShellExecute=false};
  }
  static void ConnectVpn(){
    if(ControlServer==""){Console.WriteLine("Задайте headscale в betrika.ini или войдите через приложение Tailscale.");return;}
    var info=LoginInfo();
    if(!File.Exists(info.FileName)){
      Console.WriteLine("Сначала установите Tailscale клавишей T.");return;
    }
    if(System.Windows.Forms.MessageBox.Show(
      "Войти с ПК "+Environment.MachineName+" на Headscale?\r\n"+ControlServer+
      "\r\n\r\nTailscale может переключить активную сеть. Подключение может остаться после закрытия Betrika. Входящие соединения через VPN заблокированы. Для регистрации потребуется одобрение администратора.",
      "Betrika 6.3 — Headscale",System.Windows.Forms.MessageBoxButtons.YesNo,
      System.Windows.Forms.MessageBoxIcon.Question,System.Windows.Forms.MessageBoxDefaultButton.Button2)
      !=System.Windows.Forms.DialogResult.Yes)return;
    Console.WriteLine("Следуйте инструкциям Tailscale. Если появилась ссылка, откройте её в браузере. Код Betrika используется отдельно.");
    using(var p=Process.Start(info)){
      p.WaitForExit();
      Console.WriteLine(p.ExitCode==0?"Tailscale завершил вход через Headscale.":"Вход не завершён. Проверьте службу Tailscale и подтверждение регистрации. Код: "+p.ExitCode);
    }
  }
  static void TestVpn(){
    var i=LoginInfo();
    Assert(!i.UseShellExecute && Path.IsPathRooted(i.FileName) && Path.GetFileName(i.FileName)=="tailscale.exe");
    Assert(i.Arguments=="login --login-server="+ControlServer+" --accept-dns=false --accept-routes=false --shields-up --timeout=5m");
    Console.WriteLine("Headscale login path and flags verified without login.");
  }
  static string VpnIp(){
    try{
      foreach(var adapter in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()){
        if(adapter.OperationalStatus!=System.Net.NetworkInformation.OperationalStatus.Up ||
           !adapter.Description.StartsWith("Tailscale Tunnel",StringComparison.OrdinalIgnoreCase))continue;
        foreach(var unicast in adapter.GetIPProperties().UnicastAddresses){
          byte[] b=unicast.Address.GetAddressBytes();
          if(b.Length==4&&b[0]==100&&b[1]>=64&&b[1]<=127)return unicast.Address.ToString();
        }
      }
    }catch(System.Net.NetworkInformation.NetworkInformationException){}
    return "";
  }
  static void LocalStatus(){
    string ip=VpnIp();
    Console.WriteLine("ПК: "+Environment.MachineName+"   |   Windows: "+Environment.UserName);
    Console.WriteLine("OpenSSH: "+LocalService("sshd")+"   |   Tailscale: "+LocalService("Tailscale"));
    Console.WriteLine("VPN IPv4: "+(ip==""?"нет адреса":ip)+"   |   Вход по SSH проверяется отдельно.");
  }
  static bool LoginTarget(string host,string user){
    if(String.IsNullOrEmpty(host)||host.Length>253||String.IsNullOrEmpty(user)||user.Length>128)return false;
    if(!Regex.IsMatch(user,@"\A(?:[\p{L}\d_][\p{L}\d_.-]*\\)?[\p{L}\d_][\p{L}\d_.-]*(?:@[\p{L}\d][\p{L}\d.-]*)?\z"))return false;
    IPAddress address;
    if(IPAddress.TryParse(host,out address))
      return address.ToString().Equals(host,StringComparison.OrdinalIgnoreCase)&&!host.Contains("%");
    return !Regex.IsMatch(host,@"\A[0-9.]+\z") && host.Split('.').All(
      label=>Regex.IsMatch(label,@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"));
  }
  static ProcessStartInfo AdminLoginInfo(string host,string user){
    if(!LoginTarget(host,user))throw new ArgumentException();
    var info=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"OpenSSH\ssh.exe"),
      "-F none -e none -o StrictHostKeyChecking=ask -o PreferredAuthentications=password "+
      "-o PasswordAuthentication=yes -o NumberOfPasswordPrompts=1 -o PubkeyAuthentication=no "+
      "-o ForwardAgent=no -o ClearAllForwardings=yes -o ConnectTimeout=15 -l "+user+" "+host){
      UseShellExecute=false,WorkingDirectory=Environment.SystemDirectory};
    info.EnvironmentVariables.Remove("SSH_ASKPASS");
    info.EnvironmentVariables["SSH_ASKPASS_REQUIRE"]="never";
    info.EnvironmentVariables.Remove("SSH_AUTH_SOCK");
    info.EnvironmentVariables.Remove("SSH_SK_PROVIDER");
    return info;
  }
  static void AdminLogin(){
    if(Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected){
      Console.WriteLine("Нужна интерактивная консоль Windows.");return;
    }
    Console.WriteLine("Вход с этого компьютера через Microsoft OpenSSH. Нужен доступ к TCP 22.");
    Console.Write("Имя или IP разрешённого ПК (Enter — отмена): ");
    string host=(Console.ReadLine()??"").Trim();
    if(host=="")return;
    Console.Write(@"Учётная запись Windows (имя или ДОМЕН\имя): ");
    string user=(Console.ReadLine()??"").Trim();
    if(!LoginTarget(host,user)){Console.WriteLine("Проверьте адрес и имя пользователя без пробелов. Пароль здесь не вводится.");return;}
    var info=AdminLoginInfo(host,user);
    if(!File.Exists(info.FileName)){Console.WriteLine("Установите компонент Windows «Клиент OpenSSH» на этом ПК.");return;}
    Console.WriteLine("Подключение к "+host+" от имени "+user+". Права определяет удалённая Windows.");
    Console.WriteLine("При первом входе сверьте SHA256 через [K] на целевом ПК. При несовпадении отмените вход.");
    Console.WriteLine("Пароль вводите только в запросе ssh.exe. Для выхода из SSH введите exit.");
    Console.Write("Открыть сеанс? [Y] Да, другая клавиша — отмена: ");
    var answer=Console.ReadKey(true).Key;Console.WriteLine();
    if(answer!=ConsoleKey.Y)return;
    using(var p=Process.Start(info)){
      p.WaitForExit();
      if(p.ExitCode==255)Console.WriteLine("Ошибка SSH. Проверьте адрес, доступность, отпечаток и разрешение входа по паролю.");
      else Console.WriteLine("SSH завершён. Код выхода: "+p.ExitCode);
    }
  }
  static void ShowHostKeys(){
    string tool=Path.Combine(Environment.SystemDirectory,@"OpenSSH\ssh-keygen.exe");
    if(!File.Exists(tool)){Console.WriteLine("Нет штатного ssh-keygen.exe.");return;}
    string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"ssh");
    bool found=false;
    Console.WriteLine("Стандартные открытые ключи этого ПК: "+Environment.MachineName);
    foreach(string alg in new[]{"ed25519","ecdsa","rsa"}){
      string file=Path.Combine(dir,"ssh_host_"+alg+"_key.pub");
      if(!File.Exists(file))continue;
      using(var p=Process.Start(new ProcessStartInfo(tool,"-l -E sha256 -f \""+file+"\""){
        UseShellExecute=false,WorkingDirectory=Environment.SystemDirectory})){
        p.WaitForExit();found|=p.ExitCode==0;
      }
    }
    if(!found)Console.WriteLine("Стандартные открытые ключи недоступны. Отложите вход до сверки с администратором.");
  }
  static void TestAdminLogin(){
    foreach(var host in new[]{"-V","bad host","host;echo","host\"","x\n","u@h","192.0.2.999","a..b","127.1"})
      Assert(!LoginTarget(host,"test"));
    foreach(var u in new[]{"","-V","test -o","x\n","x\"","x&y","a/b"})
      Assert(!LoginTarget("example.org",u));
    Assert(LoginTarget("2001:db8::1","test")&&LoginTarget("192.0.2.1","user@example.org"));
    var info=AdminLoginInfo("host.example.org",@"LAB\tester");
    Assert(!info.UseShellExecute&&!info.RedirectStandardInput&&!info.RedirectStandardOutput&&!info.RedirectStandardError);
    Assert(info.Arguments.EndsWith(@" -l LAB\tester host.example.org")&&info.Arguments.Contains("StrictHostKeyChecking=ask"));
    Assert(info.EnvironmentVariables["SSH_ASKPASS_REQUIRE"]=="never"&&info.Arguments.Contains("PreferredAuthentications=password"));
    Console.WriteLine("SSH login settings OK (offline)");
  }

  const string SelectInstruction="Select one exact operation for a Windows administrator. disk_c = free bytes on C. print_status = Print Spooler status. print_start = start the Print Spooler only if explicitly asked to start it. Never infer a change from a problem. For other, ambiguous or multiple operations choose none.";
  static string OpScript(string op){
    switch(op){
      case "disk_c":return "(Get-PSDrive -Name C -PSProvider FileSystem -ErrorAction Stop).Free";
      case "print_status":return "(Get-Service -Name Spooler -ErrorAction Stop).Status.ToString()";
      case "print_start":return "Start-Service -Name Spooler -ErrorAction Stop; (Get-Service -Name Spooler -ErrorAction Stop).Status.ToString()";
      default:throw new InvalidOperationException();
    }
  }
  static string ParseChoice(string response){
    var parser=new JavaScriptSerializer{MaxJsonLength=1048576,RecursionLimit=32};
    var dict=parser.DeserializeObject(response) as Dictionary<string,object>;
    if(dict==null||Entry(dict,"status")!="completed")throw new InvalidOperationException();
    var value=parser.DeserializeObject(Answer(response)) as Dictionary<string,object>;
    if(value==null||value.Count!=1)throw new InvalidOperationException();
    string op=Entry(value,"operation");
    if(op!="none")OpScript(op);
    return op;
  }
  static string ModelRequest(object body,string key){
    using(var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
    using(var client=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(60),MaxResponseContentBufferSize=1048576})
    using(var payload=new StringContent(new JavaScriptSerializer().Serialize(body),Encoding.UTF8,"application/json")){
      client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",key);
      using(var result=client.PostAsync("https://api.openai.com/v1/responses",payload).GetAwaiter().GetResult()){
        if(!result.IsSuccessStatusCode){Console.WriteLine("OpenAI HTTP "+(int)result.StatusCode);throw new InvalidOperationException();}
        return result.Content.ReadAsStringAsync().GetAwaiter().GetResult();
      }
    }
  }
  static ProcessStartInfo PlanInfo(string host,string user,string op){
    var info=AdminLoginInfo(host,user);
    info.Arguments=info.Arguments.Replace("StrictHostKeyChecking=ask","StrictHostKeyChecking=yes").Replace("-F none","-T -F none")+
      " powershell.exe -NoLogo -NoProfile -NonInteractive -Command \""+OpScript(op)+"\"";
    info.RedirectStandardOutput=true;
    return info;
  }
  static bool ValidResult(string op,string result){
    if(op=="disk_c")return Regex.IsMatch(result,@"\A[0-9]{1,20}\z");
    return (op=="print_status"||op=="print_start")&&Regex.IsMatch(result,@"\A(Running|Stopped|Paused|StartPending|StopPending|ContinuePending|PausePending)\z");
  }
  static bool ConfirmOp(string op,string reply){
    return op=="print_start"?reply=="START":(op=="disk_c"||op=="print_status")&&reply=="YES";
  }
  static void GuidedSSH(){
    if(Console.IsInputRedirected||Console.IsOutputRedirected||Console.IsErrorRedirected)return;
    Console.WriteLine("GPT + SSH | Сначала сверьте ключ ПК через K и выполните вход через A, затем exit.");
    Console.WriteLine("Можно узнать свободное место на C, проверить или запустить службу печати.");
    Console.WriteLine("Введите одну задачу без адреса, логина, пароля и других личных данных. Enter — отмена.");
    string task=Console.ReadLine();
    if(String.IsNullOrWhiteSpace(task)||task.Length>350||task.Any(Char.IsControl))return;
    Console.WriteLine("В OpenAI API ("+Model+") уйдёт задача с перечнем допустимых действий: "+task);
    Console.Write("Запрос оплачивается по тарифу API. Отправить? Введите YES: ");
    if(Console.ReadLine()!="YES")return;
    string key=ReadApiKey();
    if(String.IsNullOrEmpty(key))return;
    if(!Regex.IsMatch(key,@"\Ask-[a-zA-Z0-9_-]{10,509}\z")){Console.WriteLine("Неверный формат ключа.");return;}
    var schema=new {type="object",properties=new {operation=new {type="string",@enum=new[]{"disk_c","print_status","print_start","none"}}},
      required=new[]{"operation"},additionalProperties=false};
    string op=ParseChoice(ModelRequest(new {model=Model,instructions=SelectInstruction,input=task,store=false,max_output_tokens=512,
      text=new {format=new {type="json_schema",name="windows_action",strict=true,schema=schema}}},key));
    if(op=="none"){Console.WriteLine("Нет подходящей операции. SSH не запускался.");return;}
    Console.Write("Целевой ПК (имя или IP): ");string host=Console.ReadLine();
    Console.Write("Логин Windows на этом ПК: ");string user=Console.ReadLine();
    if(!LoginTarget(host,user)){Console.WriteLine("Проверьте адрес и логин.");return;}
    var info=PlanInfo(host,user,op);
    if(!File.Exists(info.FileName)){Console.WriteLine("Не найден клиент OpenSSH.");return;}
    Console.WriteLine("ПК: "+host+"   Windows: "+user+"\nPowerShell: "+OpScript(op));
    if(op=="print_start")Console.WriteLine("Запуск службы печати может отправить документы из очереди на печать. Требуются права Windows.");
    Console.Write("Подтвердите эту операцию. Введите "+(op=="print_start"?"START":"YES")+": ");
    if(!ConfirmOp(op,Console.ReadLine())){Console.WriteLine("Отменено.");return;}
    Console.WriteLine("Пароль Windows запрашивает ssh.exe. При ошибке подключения результат операции может быть неизвестен.");
    string result;
    using(var child=Process.Start(info)){
      var buffer=new char[129];
      int n=child.StandardOutput.ReadBlock(buffer,0,buffer.Length);
      if(n==buffer.Length){if(!child.HasExited)child.Kill();Console.WriteLine("Неожиданный объём ответа.");return;}
      child.WaitForExit();
      result=new string(buffer,0,n).Trim();
      if(child.ExitCode!=0||!ValidResult(op,result)){
        Console.WriteLine("Результат не подтверждён. Код SSH: "+child.ExitCode+". Проверьте подключение, права и состояние перед повтором.");return;
      }
    }
    string summary=op+" = "+result+(op=="disk_c"?" bytes":"");
    Console.WriteLine("Результат: "+summary);
    Console.Write("Отправить только этот результат в OpenAI API для пояснения? Отдельный платный запрос, YES: ");
    if(Console.ReadLine()=="YES"){
      Console.WriteLine("Пояснение GPT:");
      Console.WriteLine(Answer(ModelRequest(new {model=Model,store=false,input=summary,
        instructions="Explain this Windows result in Russian briefly, without commands. disk_c is free space in bytes. print_status and print_start report the observed Spooler state.",max_output_tokens=512},key)));
    }
  }
  static void TestGuided(){
    Func<string,string> fixture=payload=>Json.Serialize(new {status="completed",output=new[]{new {type="message",content=new[]{new {type="output_text",text=payload}}}}});
    foreach(string op in new[]{"disk_c","print_status","print_start","none"})
      Assert(ParseChoice(fixture(Json.Serialize(new {operation=op})))==op);
    foreach(string item in new[]{"{}","{\"operation\":\"custom\"}","{\"operation\":\"disk_c\",\"cmd\":\"x\"}"}){
      bool rejected=false;try{ParseChoice(fixture(item));}catch(InvalidOperationException){rejected=true;}Assert(rejected);
    }
    Assert(!ConfirmOp("print_start","YES")&&ConfirmOp("print_start","START")&&!ConfirmOp("other","YES"));
    Assert(!ConfirmOp("disk_c","")&&ConfirmOp("print_status","YES"));
    Assert(ValidResult("disk_c","1024")&&!ValidResult("disk_c","abc")&&!ValidResult("print_status","Running\nbad"));
    Assert(ValidResult("print_start","Running"));
    var info=PlanInfo("example.org","test","print_status");
    Assert(info.Arguments.Contains("StrictHostKeyChecking=yes")&&!info.RedirectStandardInput&&info.RedirectStandardOutput);
    Assert(info.Arguments.EndsWith("\""+OpScript("print_status")+"\"")&&!info.Arguments.Contains("Start-Service"));
    Console.WriteLine("GPT SSH selection, confirmation and output tests OK (offline)");
  }


  static void SetupMenu(){
    while(true){
      Console.WriteLine();
      Console.WriteLine("BETRIKA PORTABLE   /   6.3 "+Edition);
      LocalStatus();
      Console.WriteLine("[P] GPT и SSH — диск C и служба печати");
      Console.WriteLine("[A] Вход на другой ПК по SSH (пароль Windows)   [K] Отпечатки этого ПК");
      Console.WriteLine();
      if(!File.Exists(LoginInfo().FileName))Console.WriteLine(InstallLabel);
      else if(ControlServer=="")Console.WriteLine("Для своего Headscale задайте headscale в betrika.ini.");
      else if(VpnIp()=="")Console.WriteLine("[V] Войти в Headscale");
      else Console.WriteLine("[V] Повторный вход в VPN (только для смены профиля)");
      string ssh=LocalService("sshd");
      if(ssh=="не установлена")Console.WriteLine("[S] Установить OpenSSH Server");
      else if(ssh=="Stopped")Console.WriteLine("[H] Запустить OpenSSH Server");
      Console.WriteLine("[C] Отчёт для ChatGPT   [G] Анализ через OpenAI API ("+Model+")");
      if(Endpoint!="")Console.WriteLine("[Enter] Файлы и диагностика через "+Endpoint);
      Console.WriteLine("[R] Обновить   [Esc] Выход");
      var key=Console.ReadKey(true).Key;
      if(key==ConsoleKey.Enter&&Endpoint!=""&&System.Windows.Forms.MessageBox.Show("Отправить имя ПК на "+Endpoint+" для регистрации?","Betrika",System.Windows.Forms.MessageBoxButtons.YesNo,System.Windows.Forms.MessageBoxIcon.Question,System.Windows.Forms.MessageBoxDefaultButton.Button2)==System.Windows.Forms.DialogResult.Yes)return;
      if(key==ConsoleKey.C||key==ConsoleKey.G){
        try{if(key==ConsoleKey.C)ExportReport();else AskGPT();}
        catch(IOException){Console.WriteLine("Выберите новый файл в доступной папке.");}
        catch(Exception ex){Console.WriteLine("Операция не завершена: "+ex.GetType().Name);}
        continue;
      }
      if(key==ConsoleKey.Escape)throw new OperationCanceledException();
      try{
        if(key==ConsoleKey.P){
          try{GuidedSSH();}
          catch(Exception err){Console.WriteLine("Не удалось завершить операцию ("+err.GetType().Name+"). Перед повтором проверьте состояние ПК.");}
        }
        else if(key==ConsoleKey.A)AdminLogin();
        else if(key==ConsoleKey.K)ShowHostKeys();
        else if(key==ConsoleKey.V)ConnectVpn();
        else if(key==ConsoleKey.T&&!File.Exists(LoginInfo().FileName))ShowInstaller();
        else if(key==ConsoleKey.H&&ssh=="Stopped")LocalStartMenu();
        else if(key==ConsoleKey.S&&ssh=="не установлена")AskSsh();
      }catch(System.ComponentModel.Win32Exception e){Console.WriteLine("Действие отменено или недоступно. Код Windows: "+e.NativeErrorCode);}
    }
  }

  static bool CheckConsent(Func<double> age, Func<bool> ask, Func<string> verify){
    return age()<300 && ask() && age()<300 && verify()=="approved" && age()<300;
  }
  static bool ConfirmLocal(string name,string code){
    return System.Windows.Forms.MessageBox.Show(
      "Администратор одобрил заявку "+code+" для "+name+".\r\nРазрешить сеанс Betrika, только если вы сами передали этот код администратору?\r\n\r\nФайлы и диагностика потребуют отдельных подтверждений. Доступ SSH этим решением не выдаётся.\r\n\r\nДля завершения закройте окно клиента.",
      "Betrika 6.3 — подтверждение сеанса",System.Windows.Forms.MessageBoxButtons.YesNo,
      System.Windows.Forms.MessageBoxIcon.Question,System.Windows.Forms.MessageBoxDefaultButton.Button2)
      ==System.Windows.Forms.DialogResult.Yes;
  }
  static void ConsentTests(){
    Func<string> never=()=>{throw new Exception("Unexpected verification");};
    Assert(!CheckConsent(()=>0,()=>false,never));
    Assert(!CheckConsent(()=>300,()=>{throw new Exception("Late prompt");},never));
    double age=10;
    Assert(!CheckConsent(()=>age,()=>{age=301;return true;},never));
    Assert(!CheckConsent(()=>10,()=>true,()=>"revoked"));
    Assert(!CheckConsent(()=>10,()=>true,()=>"pending"));
    Assert(!CheckConsent(()=>10,()=>true,()=>"expired"));
    Assert(CheckConsent(()=>10,()=>true,()=>"approved"));
    Console.WriteLine("7 simulated local consent checks passed.");
  }
  static void SelfTest() { TestGuided(); TestAdminLogin(); TestPublic(); TestVpn(); TestPackage(); TestLocalStart(); ConsentTests(); TestSsh();
    var a=GenerateKey();var b=GenerateKey();
    Assert(a.Length==64&&a!=b);
    Assert(State(Json.DeserializeObject("{\"id\":\"0123456789abcdef0123456789abcdef\",\"code\":\"00000638\",\"state\":\"pending\"}") as Dictionary<string,object>,true)=="pending");
    Assert(State(Json.DeserializeObject("{\"state\":\"approved\"}") as Dictionary<string,object>,false)=="approved");
    try{State(Json.DeserializeObject("{\"state\":\"approved\",\"job\":{}}") as Dictionary<string,object>,false);throw new Exception("Accepted unexpected job");}catch(InvalidOperationException){}
    Assert(SafeLeaf("test.txt")=="test.txt"); Assert(Hash(Encoding.ASCII.GetBytes("abc"))=="ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"); try{SafeLeaf("../file");throw new Exception("Path accepted");}catch(InvalidOperationException){} Assert(Notice(new Dictionary<string,object>{{"name","report.txt"},{"size",12}}).Contains("report.txt (12 bytes)"));
    Assert(Code.IsMatch("00000021")&&!Code.IsMatch("0000021")&&!Code.IsMatch("000000211")&&!Code.IsMatch("1234")&&!Code.IsMatch("1234567A"));
    Console.WriteLine("9 client checks passed without network or transfer.");
  }
  [STAThread]
  static int Classic(string[] args) {
    try {
      if(args.Length==1&&args[0]=="--self-test"){SelfTest();return 0;}
      Configure();
      if(args.Length==1&&args[0]=="--report"){Console.WriteLine(Report());return 0;}
      if(args.Length==1&&args[0]=="--health"&&Endpoint==""){Console.WriteLine("Configure fleet in betrika.ini");return 2;}
      if(args.Length==1 && args[0]=="--status"){LocalStatus();return 0;}
      bool setup=args.Length==1 && args[0]=="--setup";
      if(!setup && args.Length>0&&(args.Length!=1||args[0]!="--health"))return 2;
      ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
      using(var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
      using(var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(20),MaxResponseContentBufferSize=MaxFile}) {
        if(!setup && args.Length==1){using(var r=http.GetAsync(Endpoint+"/healthz").GetAwaiter().GetResult()){Console.WriteLine("HTTPS health: "+(int)r.StatusCode);return r.IsSuccessStatusCode?0:1;}}
        using(var me=WindowsIdentity.GetCurrent())
          if(Process.GetCurrentProcess().SessionId==0||new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)||Console.IsInputRedirected)
            throw new InvalidOperationException("Run visibly in your normal Windows desktop session, not as administrator");
        Console.Title="Betrika Portable v6.3";
        try{SetupMenu();}catch(OperationCanceledException){return 0;}
        if(setup)return 0;
        string name=Environment.MachineName;
        if(!Name.IsMatch(name))throw new InvalidOperationException("Unsupported device name");
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",GenerateKey());
        Console.WriteLine("Betrika Portable | Файлы и диагностика");
        Console.WriteLine("PC: "+name+" | Ctrl+C closes the session.");
        var reg=Post(http,"/v1/device/register",new {name=name,version=3});
        var state=State(reg,true);
        Console.WriteLine("Код для администратора (5 минут): Betrika "+Entry(reg,"code")+" / "+name);
        Console.WriteLine("Ожидаем подтверждения администратора. Пароль Windows здесь не нужен.");
        var waiting=Stopwatch.StartNew();
        bool approved=false;
        string announced=null;
        long nextCheck=0;
        while(true){
          if(!approved&&waiting.Elapsed.TotalSeconds>=300)throw new InvalidOperationException("Pairing request expired");
          try {
            var result=Post(http,"/v1/device/poll",new {status="unknown"});
            state=State(result,false);
            if(approved && state!="approved")throw new UnauthorizedAccessException("Session no longer approved");
            if(state=="approved"&&!approved){
              bool allowed;
              try{
                allowed=CheckConsent(()=>waiting.Elapsed.TotalSeconds,
                  ()=>ConfirmLocal(name,Entry(reg,"code")),
                  ()=>State(Post(http,"/v1/device/poll",new {status="unknown"}),false));
              }catch(HttpRequestException){throw new InvalidOperationException("Cannot verify approval. Restart to retry.");}
              catch(OperationCanceledException){throw new InvalidOperationException("Verification timed out. Restart to retry.");}
              if(!allowed){Console.WriteLine("Session declined or expired.");return 0;}
              approved=true;
              Console.WriteLine("Подключено. [S] Отправить файл   [R] Получить   [D] Диагностика   [Ctrl+C] Завершить");
            }
            if(approved && state=="approved" && waiting.ElapsedMilliseconds>=nextCheck){
              nextCheck=waiting.ElapsedMilliseconds+15000;
              try {
                var item=Incoming(http);
                var currentId=Entry(item,"id");
                if(currentId!=null && currentId!=announced)Console.WriteLine(Notice(item));
                announced=currentId;
              } catch(InvalidOperationException) {
                Console.WriteLine("Incoming file check failed. Press R to retry.");
                nextCheck=waiting.ElapsedMilliseconds+60000;
              }
            }
            if(state=="revoked"||state=="expired")throw new UnauthorizedAccessException("Session expired or revoked");
          } catch(HttpRequestException){Console.WriteLine("Network temporarily unavailable; retrying.");}
          catch(OperationCanceledException){Console.WriteLine("Network timeout; retrying.");}
          if(approved && Console.KeyAvailable) {
             var k=Console.ReadKey(true).Key;
             try {
                if(k==ConsoleKey.S)SendFile(http);
                else if(k==ConsoleKey.R)ReceiveFile(http);
                else if(k==ConsoleKey.D)SendDiagnostics(http);
             }catch(Exception e){Console.WriteLine("Operation stopped: "+(e is InvalidOperationException?e.Message:e.GetType().Name));}
             Console.WriteLine("S = send; R = receive; D = diagnostic; Ctrl+C = close.");
          }
          for(int i=0;i<50;i++){if(approved && Console.KeyAvailable)break;Thread.Sleep(100);}
        }
      }
    } catch(Exception e) {
      string msg=e is UnauthorizedAccessException||e is InvalidOperationException?e.Message:e is HttpRequestException?"HTTPS request failed. Certificate validation unchanged.":e.GetType().Name;
      Console.Error.WriteLine("Stopped: "+msg);
      if(args.Length==0&&!Console.IsInputRedirected){Console.WriteLine("Enter to close.");Console.ReadLine();}
      return 1;
    }
  }
}
