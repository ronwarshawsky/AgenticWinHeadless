"""Disposable Chrome native-handoff integration test.
Requires Python mcp, and BGDESK_TEST_EXE if CLI is not installed in the default location.
Set BGDESK_CHROME_EXE for nonstandard Chrome install; BGDESK_FORCE_ACCESSIBILITY=1 tests UIA enabled.
Only a fresh, synthetic, unsigned-in profile is used.
"""
import asyncio,os,json,pathlib,subprocess,ctypes,re,uuid
from mcp import ClientSession,StdioServerParameters
from mcp.client.stdio import stdio_client
root=pathlib.Path(__file__).resolve().parents[2]/"artifacts"
root.mkdir(exist_ok=True)
d=root/("semantic-fixture-"+uuid.uuid4().hex[:10]);d.mkdir()
html=d/"fixture.html";label="BGDesk semantic fixture "+uuid.uuid4().hex[:8]
html.write_text('<!doctype html><html><head><title>'+label+'</title></head><body style="margin:0"><textarea aria-label="Fixture input" autofocus style="box-sizing:border-box;width:100vw;height:100vh;font-size:28px" oninput="document.title=\''+label+' | \'+this.value.replace(/\\n/g,\'|\')"></textarea></body></html>',encoding="utf-8")
profile=d/"profile"
chrome=os.environ.get("BGDESK_CHROME_EXE",r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe")
cli=os.environ.get("BGDESK_TEST_EXE",str(pathlib.Path(os.environ["LOCALAPPDATA"])/"Programs"/"AgenticWinHeadless"/"agenticwinheadless.exe"))
def text_of(a): return "\n".join(getattr(c,"text","") for c in a.content if getattr(c,"text",None))
def title(hwnd):
 b=ctypes.create_unicode_buffer(512);ctypes.windll.user32.GetWindowTextW(hwnd,b,512);return b.value
async def run():
 proc=subprocess.Popen([chrome,"--user-data-dir="+str(profile),"--remote-debugging-port=0",* (["--force-renderer-accessibility"] if os.environ.get("BGDESK_FORCE_ACCESSIBILITY")=="1" else []),"--no-first-run","--no-default-browser-check","--window-size=950,720","--window-position=110,110","--new-window",html.as_uri()],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
 print("FIXTURE",label,"pid",proc.pid,flush=True)
 z=StdioServerParameters(command=cli,args=["mcp"],env=os.environ.copy())
 try:
  async with stdio_client(z) as (r,w):
   async with ClientSession(r,w) as s:
    await s.initialize()
    viewer=0
    try:
     for _ in range(25):
      a=await s.call_tool("list_handoff_windows",{})
      ws=json.loads(text_of(a))["windows"];ws=[v for v in ws if label in v["title"] and v["process"].lower()=="chrome" and v["pid"]==proc.pid]
      if len(ws)==1:break
      await asyncio.sleep(.5)
     if len(ws)!=1:raise RuntimeError("disposable window not found")
     v=ws[0];print("TARGET",json.dumps(v),flush=True)
     a=await s.call_tool("open_window_view",{"pid":v["pid"],"hwnd":v["hwnd"]});print("OPEN",text_of(a),flush=True)
     m=re.search(r"viewer pid (\d+)",text_of(a))
     if not m:raise RuntimeError("handoff failed")
     viewer=int(m.group(1))
     a=await s.call_tool("screenshot",{});print("FRAME",text_of(a),flush=True)
     a=await s.call_tool("list_windows",{});items=json.loads(text_of(a));view=[i for i in items if i["title"].startswith("Window view") and str(proc.pid) in i["title"]]
     if len(view)!=1:raise RuntimeError("viewer identity mismatch")
     x0,y0,x1,y1=view[0]["rect"]; x=(x0+x1)//2;y=(y0+y1)//2
     a=await s.call_tool("click",{"x":x,"y":y});print("CLICK",text_of(a),flush=True)
     await asyncio.sleep(.5)
     a=await s.call_tool("clipboard_write",{"text":"alpha\nbeta"});print("CLIP",text_of(a),flush=True)
     a=await s.call_tool("key",{"keys":"ctrl+v"});print("PASTE",text_of(a),flush=True)
     for _ in range(16):
      current=title(v["hwnd"])
      if label+" | alpha|beta" in current: print("PASS: exact multiline text read back from actual browser",flush=True);break
      await asyncio.sleep(.5)
     else: raise RuntimeError("browser title did not confirm paste: "+current)
    finally:
     if viewer:
      a=await s.call_tool("close_window_view",{"viewer_pid":viewer});print("CLOSE",text_of(a),flush=True)
     await s.call_tool("desktop_stop",{})
 finally:
  if proc.poll() is None:proc.terminate();proc.wait(timeout=10)
asyncio.run(asyncio.wait_for(run(),120))