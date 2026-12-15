$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding
$params = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__PAYLOAD__')) | ConvertFrom-Json
Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public class UnityStartupButton { public string handle,label; public int index; public bool isDefault; }
public class UnityStartupDialog { public string handle,title,message; public int processId; public bool textComplete=true; public List<UnityStartupButton> buttons=new List<UnityStartupButton>(); }
public static class UnityStartupWindows {
  public delegate bool EnumProc(IntPtr h, IntPtr p);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, EnumProc cb, IntPtr p);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,StringBuilder s,int n);
  [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h,int n);
  [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
  [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h,uint msg,IntPtr w,StringBuilder text,uint flags,uint timeout,out IntPtr result);
  [DllImport("user32.dll",SetLastError=true)] static extern bool PostMessage(IntPtr h,uint msg,IntPtr w,IntPtr l);
  [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
  static string Class(IntPtr h){var b=new StringBuilder(256);GetClassName(h,b,b.Capacity);return b.ToString();}
  static string Text(IntPtr h,ref bool complete){var b=new StringBuilder(16384);IntPtr result;if(SendMessageTimeout(h,13,new IntPtr(b.Capacity),b,2,200,out result)==IntPtr.Zero||b.Length>=b.Capacity-1)complete=false;return b.ToString();}
  public static UnityStartupDialog Read(IntPtr h,int pid){
    var d=new UnityStartupDialog{handle=h.ToInt64().ToString(),processId=pid};d.title=Text(h,ref d.textComplete);var body=new List<string>();
    EnumChildWindows(h,delegate(IntPtr child,IntPtr unused){if(!IsWindowVisible(child))return true;var cls=Class(child);var text=Text(child,ref d.textComplete);var buttonType=GetWindowLong(child,-16)&15;if(cls=="Button"&&IsWindowEnabled(child)&&text.Length>0&&(buttonType==0||buttonType==1))d.buttons.Add(new UnityStartupButton{handle=child.ToInt64().ToString(),label=text,index=d.buttons.Count,isDefault=buttonType==1});else if((cls=="Static"||cls=="Edit")&&text.Length>0&&!body.Contains(text))body.Add(text);return true;},IntPtr.Zero);
    d.message=string.Join("\n",body.ToArray());return d;
  }
  public static List<UnityStartupDialog> Scan(int[] pids){var all=new List<UnityStartupDialog>();EnumWindows(delegate(IntPtr h,IntPtr unused){uint pid;GetWindowThreadProcessId(h,out pid);if(Array.IndexOf(pids,(int)pid)>=0&&IsWindowVisible(h)&&Class(h)=="#32770"){var d=Read(h,(int)pid);if(d.buttons.Count>0)all.Add(d);}return true;},IntPtr.Zero);return all;}
  // checkDefault: only a key:"default" answer depends on which button is the default; it moves with keyboard focus.
  public static bool Press(UnityStartupDialog expected,int index,bool checkDefault){
    var h=new IntPtr(long.Parse(expected.handle));uint pid;GetWindowThreadProcessId(h,out pid);if(pid!=(uint)expected.processId||!IsWindowVisible(h)||Class(h)!="#32770")throw new Exception("Dialog changed or closed. Inspect again.");
    var live=Read(h,expected.processId);if(!live.textComplete||live.title!=expected.title||live.message!=expected.message||live.buttons.Count!=expected.buttons.Count)throw new Exception("Dialog contents changed. Inspect again.");
    for(var i=0;i<live.buttons.Count;i++)if(live.buttons[i].label!=expected.buttons[i].label||live.buttons[i].handle!=expected.buttons[i].handle||(checkDefault&&live.buttons[i].isDefault!=expected.buttons[i].isDefault))throw new Exception("Dialog buttons changed. Inspect again.");
    if(index<0||index>=live.buttons.Count)throw new Exception("Invalid button index.");
    var button=new IntPtr(long.Parse(live.buttons[index].handle));var parent=GetParent(button);var control=GetDlgCtrlID(button);
    if(parent!=h||control<=0)throw new Exception("Button has no direct native dialog command. No button pressed.");
    // BN_CLICKED via WM_COMMAND does not depend on the dialog being active.
    // BM_CLICK can silently fail for inactive startup dialogs.
    if(!PostMessage(h,273,new IntPtr(control),button))throw new Exception("WM_COMMAND failed.");
    for(var i=0;i<50;i++){System.Threading.Thread.Sleep(100);if(!IsWindowVisible(h))return true;}return false;
  }
  // WM_CLOSE = the window's own close button: never a Submit. Only for a re-verified top-level window.
  public static bool Close(long handle,int pid,string title){
    var h=new IntPtr(handle);uint owner;GetWindowThreadProcessId(h,out owner);
    if(!IsWindow(h)||owner!=(uint)pid||!IsWindowVisible(h))throw new Exception("Window changed or closed. Inspect again.");
    var complete=true;if(Text(h,ref complete)!=title||!complete)throw new Exception("Window title changed. Inspect again.");
    if(!PostMessage(h,16,IntPtr.Zero,IntPtr.Zero))throw new Exception("WM_CLOSE failed.");
    for(var i=0;i<50;i++){System.Threading.Thread.Sleep(100);if(!IsWindow(h)||!IsWindowVisible(h))return true;}return false;
  }
}
'@
# Unity Bug Reporter (Avalonia) exposes its form through UI Automation only. Compiled on demand, read on a
# background thread with a time budget: a hung reporter must not stall the scan.
$bugReporterUia = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
public class UnityBugReporterAttachment { public string path,size; }
public class UnityBugReporterWindow {
  public string reportType,details,error; public bool? submitEnabled; public bool timedOut; public long elapsedMs;
  public List<UnityBugReporterAttachment> attachments=new List<UnityBugReporterAttachment>();
  static readonly Regex PathLike=new Regex(@"^(?:[A-Za-z]:[\\/]|\\\\|/)");
  static readonly Regex SizeLike=new Regex(@"^\d+(?:[.,]\d+)?\s*(?:B|bytes|KB|MB|GB|TB)$",RegexOptions.IgnoreCase);
  public static UnityBugReporterWindow Read(long handle,int budgetMs){
    var sw=Stopwatch.StartNew();UnityBugReporterWindow done=null;
    var t=new Thread(()=>{var r=new UnityBugReporterWindow();try{Fill(r,new IntPtr(handle));}catch(Exception e){r.error=e.Message;}done=r;});
    t.IsBackground=true;t.Start();
    if(!t.Join(budgetMs)||done==null)return new UnityBugReporterWindow{timedOut=true,elapsedMs=sw.ElapsedMilliseconds};
    done.elapsedMs=sw.ElapsedMilliseconds;return done;
  }
  static void Fill(UnityBugReporterWindow r,IntPtr h){
    var root=AutomationElement.FromHandle(h);var cr=new CacheRequest();cr.TreeFilter=Automation.RawViewCondition;
    cr.Add(AutomationElement.NameProperty);cr.Add(AutomationElement.AutomationIdProperty);cr.Add(AutomationElement.ControlTypeProperty);cr.Add(AutomationElement.IsEnabledProperty);cr.Add(ValuePattern.ValueProperty);
    AutomationElementCollection all;using(cr.Activate()){all=root.FindAll(TreeScope.Descendants,Condition.TrueCondition);}
    var inAttachments=false;string pending=null;
    foreach(AutomationElement e in all){
      var c=e.Cached;var name=c.Name??"";var id=c.AutomationId??"";var type=c.ControlType;
      if(id=="BugTypeComboBox"){var v=e.GetCachedPropertyValue(ValuePattern.ValueProperty,true) as string;if(!string.IsNullOrEmpty(v))r.reportType=v;}
      else if(id=="SubmitButton")r.submitEnabled=c.IsEnabled;
      else if(type==ControlType.Text&&name=="Attachments")inAttachments=true;
      else if(inAttachments&&type==ControlType.Button&&(name=="Add files"||name=="Add folders")){if(pending!=null)r.attachments.Add(new UnityBugReporterAttachment{path=pending});pending=null;inAttachments=false;}
      else if(inAttachments&&type==ControlType.Text){
        if(PathLike.IsMatch(name)){if(pending!=null)r.attachments.Add(new UnityBugReporterAttachment{path=pending});pending=name;}
        else if(pending!=null&&SizeLike.IsMatch(name.Trim())){r.attachments.Add(new UnityBugReporterAttachment{path=pending,size=name.Trim()});pending=null;}
      }
      else if(type==ControlType.Text&&r.details==null&&name.Contains("Crash report ID:"))r.details=name.Length>4000?name.Substring(0,4000):name;
    }
    if(pending!=null)r.attachments.Add(new UnityBugReporterAttachment{path=pending});
  }
}
'@
if ($params.action -eq 'dismiss') {
  $expected = $params.expected
  $reporter = Get-CimInstance Win32_Process -Filter "ProcessId = $([int]$expected.processId)" -ErrorAction SilentlyContinue
  if (-not $reporter -or $reporter.Name -ine 'UnityBugReporter.exe') { throw 'The bug reporter process is gone or is a different program. Inspect again.' }
  if (-not $reporter.CreationDate -or $reporter.CreationDate.ToUniversalTime().ToString('o') -ne [string]$expected.startTime) { throw 'Process identity changed (start time differs). Inspect again.' }
  $closed = [UnityStartupWindows]::Close([long]$expected.windowHandle, [int]$expected.processId, [string]$expected.title)
  @{status=if($closed){'closed'}else{'still_open'};closed=$closed;processId=[int]$expected.processId;source='win32-host';via='WM_CLOSE'} | ConvertTo-Json -Compress
  return
}
$unityProcesses = if ($params.skipDialogs) { @() } else { @(Get-Process -Name Unity -ErrorAction SilentlyContinue) }
$candidates = @()
foreach ($unityProcess in $unityProcesses) {
  if ($null -ne $params.processId -and $unityProcess.Id -ne [int]$params.processId) { continue }
  $commandLine = ''
  try { $commandLine = [string](Get-CimInstance Win32_Process -Filter "ProcessId = $($unityProcess.Id)").CommandLine } catch {}
  $project = ''
  if ($commandLine -match '(?i)(?:^|\s)-(?:projectPath|createProject)\s+(?:"([^"]+)"|(\S+))') { $project = if($Matches[1]){$Matches[1]}else{$Matches[2]} }
  if ($params.projectPath) {
    if (-not $project -or [IO.Path]::GetFullPath($project).TrimEnd('\','/') -ine [IO.Path]::GetFullPath([string]$params.projectPath).TrimEnd('\','/')) { continue }
  }
  $candidates += [pscustomobject]@{processId=[int]$unityProcess.Id;projectPath=$project}
}
$dialogs = @([UnityStartupWindows]::Scan([int[]]@($candidates | ForEach-Object {$_.processId})))
if ($params.action -eq 'answer') {
  $expected = $params.expected
  if (-not @($candidates | Where-Object {$_.processId -eq $expected.processId}).Count) { throw 'Owning Unity process no longer matches.' }
  $d = New-Object UnityStartupDialog
  $d.handle=$expected.handle; $d.title=$expected.title; $d.message=$expected.message; $d.processId=$expected.processId
  foreach($raw in $expected.buttons){$b=New-Object UnityStartupButton;$b.handle=$raw.handle;$b.label=$raw.label;$b.isDefault=[bool]$raw.isDefault;$d.buttons.Add($b)}
  $closed=[UnityStartupWindows]::Press($d,[int]$params.buttonIndex,[bool]$params.checkDefault)
  @{status=if($closed){'clicked'}else{'still_open'};closed=$closed;processId=$d.processId;source='win32-host';via='WM_COMMAND:BN_CLICKED'} | ConvertTo-Json -Compress
} else {
  $result = @($dialogs | ForEach-Object { $dialog=$_; $project=($candidates | Where-Object {$_.processId -eq $dialog.processId} | Select-Object -First 1).projectPath; $dialog | Add-Member -NotePropertyName projectPath -NotePropertyValue $project -PassThru })
  $bugReporters = @()
  if ($params.bugReporters) {
    $reporters = @(Get-CimInstance Win32_Process -Filter "Name='UnityBugReporter.exe'" -ErrorAction SilentlyContinue)
    $uiaError = $null
    if ($reporters.Count -gt 0 -and $params.bugReporterDetail) {
      try {
        Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase
        $refs = @([System.Windows.Automation.AutomationElement].Assembly.Location,[System.Windows.Automation.ControlType].Assembly.Location,[System.Windows.Rect].Assembly.Location)
        Add-Type -ReferencedAssemblies $refs -TypeDefinition $bugReporterUia
      } catch { $uiaError = $_.Exception.Message }
    }
    $budget = if ($params.uiaBudgetMs) { [int]$params.uiaBudgetMs } else { 3000 }
    foreach ($reporter in $reporters) {
      $process = Get-Process -Id $reporter.ProcessId -ErrorAction SilentlyContinue
      $handle = if ($process) { $process.MainWindowHandle.ToInt64() } else { 0 }
      $entry = [ordered]@{processId=[int]$reporter.ProcessId;parentProcessId=[int]$reporter.ParentProcessId;commandLine=[string]$reporter.CommandLine;startTime=$(if($reporter.CreationDate){$reporter.CreationDate.ToUniversalTime().ToString('o')}else{$null});title=$(if($process){[string]$process.MainWindowTitle}else{''});windowHandle=[string]$handle}
      if ($params.bugReporterDetail) {
        if ($uiaError) { $entry.window = @{error=$uiaError} }
        elseif ($handle -ne 0) { $entry.window = [UnityBugReporterWindow]::Read($handle, $budget) }
      }
      $bugReporters += [pscustomobject]$entry
    }
  }
  @{dialogs=$result;bugReporters=$bugReporters;source='win32-host';platform='win32'} | ConvertTo-Json -Depth 8 -Compress
}
