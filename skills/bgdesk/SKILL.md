---
name: bgdesk
description: Use the agenticwinheadless MCP server for background Windows computer use and GUI automation, including screenshots, mouse and keyboard input, and desktop app testing.
---

# Background desktop with BgDesk

Prefer a suitable API or CLI for the task. For Windows GUI work, use the `agenticwinheadless` MCP server when available; an explicitly named older registration may still appear as `bgdesk`. Use the user's visible desktop when explicitly requested or authorized.

The background child session runs under the user's account and shares files, profiles, and other system resources. Work areas share the session and input; they are not security boundaries. Applications may reuse an existing process or profile outside the work area.

1. Use `desktop_status` to inspect an existing session without starting a desktop, when session state matters.
2. Use `launch`, then `screenshot`. Coordinates are relative to the returned work-area image.
3. Use `click`, `drag`, `scroll`, `key`, or `type`. Inspect a fresh screenshot after a state-changing action. Use `list_windows` for window identities.
4. Respect `Not done` or takeover notices; inspect the current state before continuing. For a user-only login, CAPTCHA, or decision, use `ask_user` where available, then inspect again.
5. Call `desktop_stop` after completing GUI work. It closes the calling work area and its applications; it does not by itself sign out the shared Windows session.

Browsers and Electron apps normally use separate per-area profiles, so saved logins may be unavailable. If `launch` reports that an app reused an existing process, do not retry blindly. Elevated windows and certain whole-screen shortcuts cannot be driven. If input appears ineffective, inspect the result before retrying with `input=real`.

For an explicitly selected existing regular-desktop window, `list_handoff_windows` provides window identities. `open_window_view` parks the source window offscreen and opens its background view; provide the exact PID and window handle. A browser window is handled like another application window, with its current active tab. Chrome requires remote debugging enabled in `chrome://inspect/#remote-debugging`; Edge uses `edge://inspect`. The browser can request the user's approval for the connection, which grants the connected client debugging access to the browser profile. Verify that the screenshot updates and the application responds. Use `close_window_view` with the returned viewer PID to release the handoff without closing other layer windows. Report an unavailable or ambiguous target rather than guessing.

The host attempts to reconnect the existing child session without logging it off or closing its applications, including when Windows denies session-information queries. Preserve conflicting startup entries and investigate an unavailable agent without automatically ending its session. Automatic idle host shutdown is a development feature and may be held back by older MCP clients.
