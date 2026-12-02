"use strict";

const HOST = "com.agenticwinheadless.browser_bridge";
const RETRY = "reconnect-native-host";
// A lease is local to this extension connection and is lost on restart; it never
// tries to restore a tab after an unobserved change.
const backgroundLeases = new Map();
const debuggerLeases = new Map();
const captureChunkSize = 512 * 1024;
const maxCaptureSize = 24 * 1024 * 1024;

chrome.debugger.onDetach.addListener(source => {
  for (const lease of debuggerLeases.values()) if (lease.tabId === source.tabId) lease.attached = false;
});

async function checkedDebuggerLease(request) {
  const lease = debuggerLeases.get(request.window_id);
  if (!lease || !lease.attached || lease.id !== request.lease) throw new Error("Browser view is no longer attached");
  const tab = await chrome.tabs.get(lease.tabId);
  if (tab.incognito || tab.windowId !== lease.windowId || typeof tab.url !== "string" || tab.url.length > 8192)
    throw new Error("Browser tab identity changed");
  return {lease, tab};
}

async function detachDebuggerLease(lease) {
  try {
    if (lease.attached) { lease.attached = false; await chrome.debugger.detach({tabId: lease.tabId}); }
  } finally { debuggerLeases.delete(lease.windowId); }
}

function inputKey(key) {
  const keys = {8:["Backspace","Backspace"], 9:["Tab","Tab"], 13:["Enter","Enter"], 33:["PageUp","PageUp"],
    34:["PageDown","PageDown"], 35:["End","End"], 36:["Home","Home"], 37:["ArrowLeft","ArrowLeft"],
    38:["ArrowUp","ArrowUp"], 39:["ArrowRight","ArrowRight"], 40:["ArrowDown","ArrowDown"], 46:["Delete","Delete"]};
  if (keys[key]) return keys[key];
  if (key >= 65 && key <= 90) return [String.fromCharCode(key).toLowerCase(), "Key" + String.fromCharCode(key)];
  if (key >= 48 && key <= 57) return [String.fromCharCode(key), "Digit" + String.fromCharCode(key)];
  throw new Error("Unsupported browser shortcut");
}
chrome.tabs.onActivated.addListener(({ windowId, tabId }) => {
  const lease = backgroundLeases.get(windowId);
  if (!lease) return;
  if (lease.expectActivation === tabId) lease.expectActivation = null;
  else lease.intervened = true;
});
let port;

async function handleRequest(request) {
  if (!request || typeof request.id !== "string" || request.id.length > 128) {
    throw new Error("Invalid request identifier");
  }
  if (request.operation === "snapshot") {
    const tabs = await chrome.tabs.query({});
    return { id: request.id, ok: true, browser: navigator.userAgent.includes(" Edg/") ? "msedge.exe" : "chrome.exe", tabs: tabs.filter(tab => tab.incognito !== true && Number.isInteger(tab.id) && Number.isInteger(tab.windowId) && typeof tab.url === "string").map(tab => ({ id: tab.id, window_id: tab.windowId, title: tab.title || "", url: tab.url, active: tab.active === true })) };
  }
  if (request.operation === "debug_open" && Number.isInteger(request.tab_id) && Number.isInteger(request.window_id) &&
      typeof request.url === "string" && request.url.length <= 8192 && typeof request.lease === "string" && /^[a-f0-9]{32}$/.test(request.lease)) {
    if (debuggerLeases.has(request.window_id) || backgroundLeases.has(request.window_id)) throw new Error("Window already has a background view");
    const tab = await chrome.tabs.get(request.tab_id);
    if (tab.incognito || tab.windowId !== request.window_id || tab.url !== request.url) throw new Error("Tab changed before attachment");
    const lease = {id:request.lease, tabId:tab.id, windowId:tab.windowId, attached:false, capture:null};
    debuggerLeases.set(tab.windowId, lease);
    try {
      await chrome.debugger.attach({tabId:tab.id}, "1.3"); lease.attached = true;
      await chrome.debugger.sendCommand({tabId:tab.id}, "Page.enable");
      await chrome.debugger.sendCommand({tabId:tab.id}, "Emulation.setFocusEmulationEnabled", {enabled:true});
      const checked = await checkedDebuggerLease(request);
      if (checked.tab.url !== request.url) throw new Error("Tab changed during attachment");
      return {id:request.id, ok:true};
    } catch (error) { try { await detachDebuggerLease(lease); } catch (_) {} throw error; }
  }
  if (request.operation === "debug_check") {
    const {tab} = await checkedDebuggerLease(request);
    return {id:request.id, ok:true, url:tab.url, active:tab.active === true};
  }
  if (request.operation === "debug_close") {
    const lease = debuggerLeases.get(request.window_id);
    if (!lease || lease.id !== request.lease) return {id:request.id, ok:true, closed:false};
    await detachDebuggerLease(lease);
    return {id:request.id, ok:true, closed:true};
  }
  if (request.operation === "debug_capture") {
    const {lease, tab} = await checkedDebuggerLease(request);
    const target = {tabId:lease.tabId};
    const before = (await chrome.debugger.sendCommand(target, "Page.getLayoutMetrics")).cssVisualViewport;
    const shot = await chrome.debugger.sendCommand(target, "Page.captureScreenshot", {format:"png", fromSurface:true});
    const after = (await chrome.debugger.sendCommand(target, "Page.getLayoutMetrics")).cssVisualViewport;
    const checked = await checkedDebuggerLease(request);
    if (checked.tab.url !== tab.url || !before || !after || before.clientWidth !== after.clientWidth || before.clientHeight !== after.clientHeight ||
        !Number.isFinite(after.clientWidth) || !Number.isFinite(after.clientHeight) || after.clientWidth <= 0 || after.clientHeight <= 0 ||
        typeof shot.data !== "string" || shot.data.length === 0 || shot.data.length > maxCaptureSize) throw new Error("Browser page changed or capture is unavailable");
    const capture = {id:crypto.randomUUID(), url:tab.url, data:shot.data, width:after.clientWidth, height:after.clientHeight};
    lease.capture = capture;
    return {id:request.id, ok:true, capture_id:capture.id, url:capture.url, width:capture.width, height:capture.height,
      length:capture.data.length, chunk:capture.data.slice(0, captureChunkSize)};
  }
  if (request.operation === "debug_chunk") {
    const {lease, tab} = await checkedDebuggerLease(request);
    const capture = lease.capture;
    if (!capture || capture.id !== request.capture_id || capture.url !== tab.url || !Number.isInteger(request.offset) ||
        request.offset < 0 || request.offset >= capture.data.length) throw new Error("Browser capture is no longer current");
    return {id:request.id, ok:true, chunk:capture.data.slice(request.offset, request.offset + captureChunkSize)};
  }
  if (request.operation === "debug_action") {
    const {lease, tab} = await checkedDebuggerLease(request);
    const capture = lease.capture;
    if (!capture || capture.id !== request.capture_id || capture.url !== tab.url) throw new Error("Refresh the browser view before acting");
    const target = {tabId:lease.tabId};
    const viewport = (await chrome.debugger.sendCommand(target, "Page.getLayoutMetrics")).cssVisualViewport;
    if (!viewport || viewport.clientWidth !== capture.width || viewport.clientHeight !== capture.height)
      throw new Error("Browser viewport changed; refresh before acting");
    if (request.kind === "click" || request.kind === "scroll") {
      if (!Number.isFinite(request.x) || !Number.isFinite(request.y) || request.x < 0 || request.y < 0 || request.x >= capture.width || request.y >= capture.height)
        throw new Error("Input is outside the captured page");
      if (request.kind === "click") {
        await chrome.debugger.sendCommand(target, "Input.dispatchMouseEvent", {type:"mousePressed", x:request.x, y:request.y, button:"left", clickCount:1});
        await chrome.debugger.sendCommand(target, "Input.dispatchMouseEvent", {type:"mouseReleased", x:request.x, y:request.y, button:"left", clickCount:1});
      } else {
        if (!Number.isInteger(request.delta) || !request.delta || Math.abs(request.delta) > 1200) throw new Error("Invalid scroll delta");
        await chrome.debugger.sendCommand(target, "Input.dispatchMouseEvent", {type:"mouseWheel", x:request.x, y:request.y, deltaX:0, deltaY:-request.delta});
      }
    } else if (request.kind === "text") {
      if (typeof request.text !== "string" || request.text.length > 4096 || /[\u0000-\u001f\u007f]/.test(request.text)) throw new Error("Invalid browser text");
      await chrome.debugger.sendCommand(target, "Input.insertText", {text:request.text});
    } else if (request.kind === "key" || request.kind === "chord") {
      if (!Number.isInteger(request.key)) throw new Error("Invalid key");
      const [key, code] = inputKey(request.key);
      const modifiers = (request.alt ? 1 : 0) | (request.ctrl ? 2 : 0) | (request.shift ? 8 : 0);
      if (request.alt && (request.key === 9 || request.key === 115)) throw new Error("Unsupported shortcut");
      const event = {key, code, windowsVirtualKeyCode:request.key, nativeVirtualKeyCode:request.key, modifiers};
      await chrome.debugger.sendCommand(target, "Input.dispatchKeyEvent", {type:"keyDown", ...event});
      await chrome.debugger.sendCommand(target, "Input.dispatchKeyEvent", {type:"keyUp", ...event});
    } else throw new Error("Unsupported browser input");
    return {id:request.id, ok:true};
  }
  throw new Error("Unsupported request");
}

function connect() {
  if (port) return;
  try {
    port = chrome.runtime.connectNative(HOST);
    const currentPort = port;
    currentPort.onMessage.addListener(request => {
      handleRequest(request).then(response => currentPort.postMessage(response)).catch(() => {
        if (typeof request?.id === "string") {
          try { currentPort.postMessage({ id: request.id, ok: false, error: "Browser operation failed" }); } catch (_) { /* Connection closed. */ }
        }
      });
    });
    currentPort.onDisconnect.addListener(() => {
      if (port !== currentPort) return;
      port = undefined;
      for (const lease of debuggerLeases.values()) void detachDebuggerLease(lease).catch(() => {});
      chrome.alarms.create(RETRY, { delayInMinutes: 0.5 });
    });
  } catch (_) {
    port = undefined;
    chrome.alarms.create(RETRY, { delayInMinutes: 0.5 });
  }
}

chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
chrome.alarms.onAlarm.addListener(alarm => { if (alarm.name === RETRY) connect(); });
connect();
