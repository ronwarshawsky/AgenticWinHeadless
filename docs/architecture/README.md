# BgDesk architecture

This guide describes the architecture in this checkout. It distinguishes a Windows session, the shared background desktop, an agent's work area, and a viewer connection. Features and operational limits should be checked against the linked source when changing them; the existence of code or a passing unit test does not by itself prove a particular Windows or Remote Desktop runtime supports an operation.

## Overview

BgDesk lets agents operate Windows applications on a background desktop while the user's ordinary desktop remains available. A Windows child session runs under the same account and contains one shared desktop. BgDesk divides that desktop into work areas, also called **layers**. Each MCP server process has a key for its own area; its screenshots and coordinates are relative to that area. The native viewer shows the whole background desktop. The browser-based agent workplace shows individual areas and their activity.

```mermaid
flowchart LR
  subgraph Main[User's Windows session]
    C[Codex or other MCP client] <-->|stdio / MCP| M[agenticwinheadless MCP process]
    U[User] --> V[BgDesk host and native viewer]
    U --> B[Browser workplace]
    B <-->|loopback HTTP and WebSocket| V
    M <-->|current-user named pipe| A
    V <-->|current-user named pipe| A
    V <-->|loopback Remote Desktop| D
  end
  subgraph Child[Background Windows child session]
    A[BgDesk agent] --> D[One shared Windows desktop]
    D --> L1[Work area 1]
    D --> L2[Work area 2]
    D --> LN[Other work areas]
  end
```

The CLI/MCP process is in the user's session, as is the host, which owns the Remote Desktop control, tray and local workplace server. The background agent runs in the child session and performs desktop operations. Client requests cross a local, current-user named pipe as JSON lines. `desktop_status` is read-only: it probes existing components without starting a session or allocating an area. See [CLI entry point](../../src/bgdesk/Program.cs), [MCP server](../../src/bgdesk/Mcp.cs), [host](../../src/bgdeskw/HostForm.cs), [agent](../../src/bgdeskw/Agent.cs) and [shared protocol](../../src/Shared/Common.cs).

## Desktop, work areas and ownership

The default desktop is 6360 × 3228 pixels. Its maximum layout is four columns by three rows of 1440 × 900 areas, with 120-pixel spacing and a 48-pixel taskbar allowance. An MCP process creates an area when it first needs one; the agent associates that area with its connection and normally releases it when that connection ends. A connection that replaces an old owner must not have its area released by the old connection's cleanup. The area key is an operational identifier, not a Windows account or independent Windows session. See [layout calculations](../../src/Shared/DesktopLayout.cs), [area management](../../src/bgdeskw/Layers.cs) and [agent connection handling](../../src/bgdeskw/Agent.cs).

| Desktop preset | Maximum work areas |
| --- | ---: |
| 1680 × 1188 | 1 |
| 3240 × 2208 | 4 |
| 6360 × 3228 | 12 |

Explicit CLI dimensions can be different; if a standard tile does not fit, the implementation uses the screen working area as one area. An area is a region of the shared desktop, not a separate desktop or security boundary. Applications still run under the same Windows user and share the session's OS resources. Layout, containment, process jobs and input routing reduce accidental interference; they do not provide tenant isolation. Some applications delegate windows to other processes, so window claiming and cleanup can require extra verification.

The containment code keeps associated windows in their area and handles windows created by another process for a launch. A job object helps track and terminate owned processes, while window ownership and restoration checks handle cases that do not follow a simple process tree. If cleanup cannot be verified, the area can remain in a recovery state rather than being silently reused. See [containment](../../src/bgdeskw/Containment.cs), [area lifecycle](../../src/bgdeskw/AreaLifecycle.cs) and [window handoff](../../src/bgdeskw/WindowHandoff.cs).

## Input, capture and user control

An area screenshot is captured from that rectangle of the actual child-session desktop. Coordinates sent to tools are checked and translated from area-relative coordinates. Where supported, the agent uses in-place window input so another area need not lose focus; otherwise operations take a turn using the shared Windows pointer and keyboard. There is still one real foreground and input state in the child session. Clipboard operations and user control have corresponding coordination rules. See [agent routing](../../src/bgdeskw/Agent.cs), [in-place input](../../src/bgdeskw/Fusion.cs), [real input](../../src/bgdeskw/Input.cs) and [layer coordination](../../src/bgdeskw/Layers.cs).

The workplace can show an area and its activity, let the user take and return control, and surface `ask_user` requests. Area close and reset affect the selected area's applications; the external Codex process is not itself restarted. A reset or a reconnect after destructive replacement requires an agent to take a fresh screenshot before acting. Existing-window and console views use separate handoff paths with their own restoration and identity checks. Chrome and Edge use the same native window view, with a browser-approved local debugging connection that keeps the selected tab rendering while the native window is captured. See [workplace](../../src/bgdeskw/Workplace.cs), [control](../../src/bgdeskw/Control.cs), [window view](../../src/bgdeskw/WindowView.cs), [window source](../../src/bgdeskw/WindowSource.cs), [browser frame refresh](../../src/bgdeskw/ChromiumFrameRefresh.cs) and [console view](../../src/bgdeskw/ConsoleView.cs).

## Native viewer and display settings

The viewer's **Desktop** menu provides zoom in, zoom out, fit, an optional overlay of work-area boundaries and labels, resolution presets, viewer reconnect, background-session restart and shutdown. Zoom and the overlay are viewer presentation controls; they do not resize or create agent work areas. The overlay is drawn over the viewer and uses the workplace's current area information. See [menu implementation](../../src/bgdeskw/HostMenu.cs) and [overlay](../../src/bgdeskw/AreaOverlay.cs).

A resolution selection offers three paths:

1. **Apply live:** the host asks the agent to pause coordinated operations and validate that every occupied area's slot and rectangle will remain unchanged. A change that moves an occupied area or removes its slot is rejected. The host requests the Remote Desktop display change, waits for the agent to observe the target dimensions, and commits the new layout. Agents are then required to refresh their screenshots. If the change fails, the host attempts to restore the previous dimensions; an unverified display state blocks further coordinated actions until recovery.
2. **Restart now:** save the selection as pending, ask for confirmation and restart the whole background session. All work areas and their applications close.
3. **Apply on next restart:** save the pending selection without closing the current session. The pending choice applies when a new background session is started, not merely when a viewer reconnects to an existing one.

The settings file keeps active and pending preset dimensions. An explicit `up` size takes precedence for that invocation. Reopening a viewer onto an existing session keeps that session's dimensions. Live resizing depends on the Remote Desktop control and Windows confirming the requested change; a request being accepted is not proof that the display actually changed. See [display settings](../../src/Shared/DisplaySettings.cs), [layout gate](../../src/bgdeskw/LayoutLifecycle.cs) and [session coordinator](../../src/bgdeskw/SessionAction.cs).

## Reconnect, restart, shutdown and update

- **Reconnect viewer** repairs or checks the viewer's connection to the existing child session and verifies the background agent. It is intended to preserve that session and its applications.
- **Restart background session** logs off the child session and starts a new one after the old session ends. It closes every area and application in that session. A pending display preset is applied to the new session.
- **Shut down background session** logs off the child session without immediately starting a replacement. A later request can start a session again. Both session actions ask for confirmation because unsaved work can be lost.
- **Reconnect workplace** is a browser-page connection operation. It checks the host and child-session agent; it does not force an external Codex client to reconnect or start a stopped host.
- **In-place update** replaces the installed executables while external MCP clients remain running. It closes their current areas and applications and restarts the host and agent in the existing child session. In-flight work may need a retry. Existing clients get a fresh area on a subsequent request and must take a fresh screenshot before acting. Current handoffs must be closed and the updater requires a free area for its helper. An executable backup can remain while an older client has it open. See [update script](../../src/bgdesk-update/update.ps1) and [preflight](../../src/bgdesk-update/preflight.ps1).

For full session actions, a separate coordinator verifies the host, agent and child-session identity, serializes lifecycle changes, pauses area operations, records keys requiring reconnection, then requests logoff. Restart waits for the old session to end and verifies the replacement agent and target dimensions. A token-bound restart notice carries the screenshot requirement into the next agent; malformed notice data is handled conservatively. A host reconnect alone does not transfer live area ownership. See [session action](../../src/bgdeskw/SessionAction.cs), [restart notice](../../src/Shared/RestartNotice.cs) and [area lifecycle](../../src/bgdeskw/AreaLifecycle.cs).

The host also has an idle lifecycle. Its idle check requires an empty and responsive background desktop, rechecks under a lifecycle mutex, and avoids treating unknown state or legacy clients as safely idle. A visible viewer prevents that idle shutdown. See [host idle handling](../../src/bgdeskw/HostForm.cs) and [desktop lifecycle](../../src/Shared/DesktopLifecycle.cs).

## Local state and trust boundaries

The host stores per-user runtime data in `%LOCALAPPDATA%\BgDesk-Codex`, including `host.json` for host identity and state, `web.token` for workplace access, `display-settings.json` for display preferences, and a temporary `restart-notice.json` when reconnection notices must survive a session action. Diagnostics and startup integration are implemented separately; avoid publishing their contents without checking for sensitive information. See [common state](../../src/Shared/Common.cs), [diagnostics](../../src/Shared/Diagnostics.cs) and [startup entries](../../src/bgdeskw/StartupEntries.cs).

The workplace binds to loopback, checks the request host and WebSocket origin, uses a locally stored random token exchanged for an `HttpOnly; SameSite=Strict` cookie, and sends a restrictive content security policy. The named-pipe clients use current-user access. These controls limit access to local interfaces; they do not isolate agents from other code running as the same Windows user. Treat the workplace token, session data, screenshots, clipboard, and any application credentials as sensitive. See [web hub](../../src/bgdeskw/WebHub.cs) and [shared pipe client](../../src/Shared/Common.cs).

## Operating and diagnosing

```powershell
agenticwinheadless status       # existing host, child session and agent status
agenticwinheadless diagnose     # bounded status probe; inspect readiness separately
agenticwinheadless workplace    # open the local workplace
agenticwinheadless up           # ensure a background desktop is available
agenticwinheadless down         # log off the entire background session
.\deploy-agenticwinheadless.cmd # build and update the installed instance
```

Check status and the reported failure before retrying an interrupted update or session action. A healthy pipe or a successful build does not establish that a native viewer interaction, actual live display resize, application input, or end-to-end reconnection succeeded. Validate the specific user-facing path and relevant Windows environment when changing those behaviors. For builds, installation and the currently documented limitations, see the [project README](../../README.md).
