# WinCon V2.1

> [!IMPORTANT]
> This version adds notifications and local dialogs to V2.0.0. The API version stays at 1. Earlier sources are available under tags `v1.0.0` and `v2.0.0`.

## Desktop notifications

Check for `notice` in `/health` capabilities. Send JSON to `POST /notice` with content type `application/json`.

```json
{"title":"Finished","body":"Processed three items.","mode":"popup","duration_seconds":10,"client_request_id":"notice-001"}
```

| Mode | Behavior | Title / body limit in UTF-16 code units |
|---|---|---|
| `windows` (default) | Windows controls visibility and timing. Omit the duration. | 63 / 255 |
| `popup` | Non-activating window centered on the primary display. Defaults to 10 seconds. Use 0 for manual dismissal or up to 86,400 seconds. | 256 / 8,192 |

Supply a nonblank title and body. HTTP 200 with `accepted` confirms submission. It cannot confirm that someone read the message. Invalid or oversized requests return 400, a conflicting popup returns 409, and a locked or disconnected session returns 423. An optional `client_request_id` (up to 128 characters) allows a retry to return the existing receipt while retained. Reusing it with different content returns 400. No automatic notifications are sent.

The first Windows notification registers a display name and a notification identifier under `HKCU\Software\Classes\AppUserModelId\WinCon.Desktop` for the current user. It registers no executable or click action. Disabled notifications return 501 when reported by Windows. Reuse the same ID from the first attempt to avoid duplicate notifications. Use duration 0 for long popup messages.

When rolling back, restore the original `Config/WinCon.V2.json` with the V2.0.0 binaries. The old reader rejects the new `display_language` field.

## Local archive password

When `archive_password_prompt` is available, send `password_prompt: true` instead of `password` for a `compress` or `extract` job on `POST /file`. For compression use 7z or ZIP with `encryption` set to `aes256`. The job waits on the PC, within the existing job deadline. Check the source and destination before entering a value. Dismissing the prompt cancels the job. A locked desktop or conflicting dialog can cause a job error (`locked` or `busy`). The password is used for that job only. It is omitted from responses, receipts and logs, but can be visible in the 7-Zip process arguments.

The whole password dialog uses [Windows capture exclusion](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity). On Windows 10 version 2004 and later, screenshots and post-input images show the area behind the dialog. Older systems may show an empty window. WinCon also excludes the dialog from `/ui` candidates and results. If Windows cannot apply protection, the dialog stays closed and only that job fails with `not_supported`. This does not cover every capture method or external cameras.

## Local tool check

Run `WinCon.exe --tools` locally to check the installation files without starting a server. This does not test connectivity or sign-in. Missing Tailscale links to the [official download page](https://tailscale.com/download/windows). When 7-Zip is absent on Windows x64, confirm locally to download 26.06 from the [official source](https://www.7-zip.org/download.html) to `Data/Downloads`. WinCon checks the [published SHA-256](https://github.com/microsoft/winget-pkgs/blob/master/manifests/7/7zip/7zip/26.06/7zip.7zip.installer.yaml) and preserves existing files. No installer is bundled, launched or updated. Check `seven_zip_path` and the official page for an incomplete or outdated installation. See the [7-Zip license](https://www.7-zip.org/license.txt).

## Display language

Set `display_language` in `Config/WinCon.V2.json` to `Japanese`, `English`, or the stem of a UTF-8 JSON file in `Bin/Languages`. The default `auto` selects Japanese on Japanese Windows and English otherwise. Use the numeric keys in the supplied files for translations. Missing strings or unreadable packs fall back to embedded English. Restart to apply changes. The supplied title and body and existing API responses are unchanged.

## Development checks

Run [Test-V21.ps1](Tests/V2.1/Test-V21.ps1) with PowerShell 7.5 or later to build the validation host and check it without a listener or visible notifications. On an unlocked desktop, `-CheckDialog` briefly opens a sample prompt. It captures a small part of the field in memory, checks that only the test background appears, verifies `/ui` exclusion and cancels without entering a password. Use `-ShowNotices` to display one Windows notification and one centered popup.

> [!NOTE]
> With PowerShell 7.4 or later, `Build-WinCon.ps1` builds a validation host in `Bin-V2/Bin` for port 18767. Settings, logs, data and temporary files live under `Bin-V2`. Measurements and build intermediates live under `Work-V2`. [Test-ReleaseLayout.ps1](Tests/V2/Test-ReleaseLayout.ps1) checks the standalone package without stage flags or synthetic screen fixtures.
>
> The tests cover app controls and launch behavior, process resource usage, screen capture, input, file operations and 7-Zip archives.
>
> **V1 compatibility** — V1 ignores unknown fields such as `note` in legacy `/app` launch requests. V2 returns HTTP 400 (`invalid_request`) and does not launch the app.
>
> The instructions below apply to V1 (tag `v1.0.0`). Do not use the V1 installation instructions or `Install-WinCon.ps1` with this V2 build.

## WinCon V1

[日本語版 README](README.ja.md)

WinCon (Windows Control) is an HTTP API server for remotely controlling a Windows PC over Tailscale.

It was developed so that the personal AI agent "Muse" could operate a Windows PC, but it has no Muse-specific behavior and can also be used from any general-purpose HTTP client. Through the HTTP API, you can perform a wide range of operations on a Windows PC, including command execution, file operations, screen capture, and mouse and keyboard input.

> [!CAUTION]
> **WinCon has no authentication whatsoever.**
>
> Any user or process on a device that can connect to WinCon can run arbitrary commands with the privileges of the Windows user running WinCon. They can also view, modify, and delete files, capture the screen, and more. Other users and processes on the same PC can likewise operate it through any route that is allowed to connect.
>
> **Before starting WinCon, be sure to restrict the allowed sources with Tailscale ACLs.**
>
> - Tailscale's default ACL allows connections between all devices in the tailnet. If left unconfigured, every device in the tailnet can connect to WinCon.
> - Allow connections only from trusted controlling devices and the target Windows PC itself.
> - Verify that devices you have not allowed cannot connect.
> - Never expose WinCon to the internet. Exposing the WinCon port externally through Tailscale Funnel or device sharing is also prohibited.
>
> WinCon's security depends on network access restrictions such as Tailscale ACLs. Use it at your own risk.

WinCon restricts its listening address to the Tailscale IPv4 address only, and additionally restricts access through source IP checks and a Windows Firewall inbound rule. We have confirmed on real hardware that devices on the same LAN cannot connect. However, these measures are not a substitute for restricting sources with ACLs.

## Key Features

| Feature | Overview |
| --- | --- |
| Command execution | Run commands on Windows and retrieve the results |
| File operations | Operate on files and folders, upload, and download |
| Screen capture | Retrieve the list of connected monitors and screen images |
| UI element retrieval | Retrieve UI elements and position information for a specified application |
| Mouse operations | Click, drag, scroll, and more |
| Keyboard operations | Key input, multi-key input, and text input |
| App operations | Launch Windows applications |
| Stop/restart WinCon | Stop and restart WinCon itself (this is not a Windows OS power operation, and running applications are not closed) |
| Status check | Check the server's running status, available features, and request processing status |

## Requirements

### Runtime Environment

- Verified on real hardware with Windows 11 (x64). Windows 10 has not been verified.
- Tailscale
- Properly configured Tailscale ACLs
- Windows administrator privileges for the initial installation

WinCon is built as a self-contained application, so there is no need to separately install .NET on the target Windows PC.

Regular execution tasks run without privilege elevation and start only while the specified Windows user is logged on. Connections are not possible while no one is signed in.

### Build Environment

- .NET 10 SDK
- PowerShell

Prebuilt binaries are not distributed. If you want to use WinCon, build it yourself.

## Build and Installation

### 1. Pre-checks

Before starting WinCon, verify that the allowed sources are properly restricted by Tailscale ACLs.

Because there is no authentication, it is essential to limit the devices that can connect to a trusted set.

### 2. Build

`Build-WinCon.ps1` is a build script that uses the .NET 10 SDK to output a self-contained build for Windows x64 to `Bin`.

### 3. Files and Folders to Deploy

In addition to the built `Bin`, deploy the following files and folders:

- `Config/WinCon.example.json`: Template for the configuration file
- `Licenses`: License-related files
- `Work`: Working folder (the base for relative paths in file operations; it does not define an access boundary)
- `Data`: Data storage folder
- `Logs`: Log storage folder

Place `Work`, `Data`, and `Logs` at the same level as `Bin`.

The configuration file is `Config/WinCon.json`, which is automatically generated with default values on first launch. The default port is 18765. To change the port, edit this configuration file.

### 4. Initial Installation

Use `Install-WinCon.ps1` for the initial installation.

This script registers a task that launches WinCon without privilege elevation while the specified Windows user is logged on, and a Windows Firewall inbound rule restricted to the Tailscale interface.

Administrator privileges are required for the initial installation.

Specify the target Windows user with `-InteractiveUser`. Using `-WhatIf` lets you preview what will be registered and which port will be configured.

### 5. Connection Target and Network Settings

Prefer the Tailscale MagicDNS name as the connection target. The Tailscale IPv4 address can also be used as a fallback.

If you change the connection port, make sure the settings on the controlling device, the Tailscale ACLs, and the Windows Firewall inbound rule all match.

If WinCon starts before Tailscale, it stays resident, checks periodically, and begins listening as soon as a Tailscale address is assigned.

## API Overview

WinCon operates the Windows PC through an HTTP API.

You can check the available features in `data.capabilities` of the `GET /health` response.

### Endpoint List

| Method | Endpoint | Overview |
| --- | --- | --- |
| GET | `/health` | Check running status and available features |
| POST | `/command` | Execute commands |
| GET | `/job` | Retrieve job information |
| GET | `/job/{id}` | Retrieve information for a specified job |
| POST | `/file` | File and folder operations |
| GET | `/file/download` | Download a file |
| POST | `/file/upload` | Upload a file |
| GET | `/screen` | Capture the screen of a specified monitor |
| GET | `/screen/monitors` | Retrieve the monitor configuration |
| POST | `/ui` | Retrieve UI elements of an application |
| POST | `/input` | Mouse and keyboard input |
| POST | `/app` | Launch an application |
| POST | `/system` | Stop or restart WinCon itself |
| GET | `/requests` | Check the processing status of a specified request |

### Common Response Format

JSON API responses return `ok: true` and `data` on success.

On failure, they return `ok: false` and `error`. `error` contains the following information:

- `code`: Error code
- `message`: Description of the error
- `retryable`: Whether the request can be retried

Even on failure, additional information may be included in `data`.

Some APIs retrieve or transfer data, including APIs for file transfers and screen images.

### File Operations

Relative paths in file operations are based on the `Work` folder. `Work` is merely a reference location and not a limit on the scope of operations. File operations are performed on anything reachable with the privileges of the Windows user running WinCon.

### Screen Capture and Input Operations

Monitor numbers start from 0.

For input operations that specify coordinates, use the retrieved monitor configuration information and `layout_fingerprint`.

The position information of UI elements is returned relative to the screen image of the corresponding monitor.

### Request Processing Status

For supported state-changing APIs, `client_request_id` can be used to prevent duplicate requests and check processing status.

A request's status is one of the following:

| Status | Meaning |
| --- | --- |
| `received` | Request has been received |
| `running` | Being processed |
| `done` | Completed successfully |
| `failed` | Completed abnormally |

Processing records are retained for 10 minutes by default after completion. The default maximum number of records is 200. Records that exceed the retention period or the limit are removed, and after that, duplicate prevention no longer works even with the same `client_request_id`.

Querying the status does not delete the record.

If `not_found` is returned, it does not guarantee that the target request was not executed. Treat whether it was executed as unknown.

### Differences in Available Features

In a normal launch, the command execution, job retrieval, and app operation APIs are enabled.

In isolated test environments where these modules are not registered, the corresponding APIs return `not_supported`.

## Known Limitations

- While the screen is locked, a UAC dialog is displayed, or the session is disconnected, screen capture, UI element retrieval, and input operations fail with a `locked` error. Command execution, file operations, and app launching continue to work.
- Applications that require administrator privileges cannot be launched, and WinCon returns `not_supported`. The UAC dialog itself also cannot be operated.
- Exclusive fullscreen applications and protected content may produce a black image in screen capture.
- Connections are not possible while no one is signed in. Connections are also not possible during sleep (the connection recovers automatically after resuming).

## Testing and Verification

WinCon includes test scripts for verifying the foundational features and API behavior.

| Script | What it verifies |
| --- | --- |
| `Tests/Test-Foundation.ps1` | Verification of foundational features in an isolated HTTP environment |
| `Tests/Test-SystemLive.ps1` | Verification of operation on a Windows PC using the self-contained build |
| `Tests/Test-MuseApi.ps1` | Verification of the API against a running WinCon |

### Foundation Verification

The following options are available in `Test-Foundation.ps1`:

- `-LargeTransfer`: Verification including a 1 GiB file transfer
- `-Mode desktop-live`: Verification using input to a dedicated window and the clipboard
- `-Mode desktop-text`: Verification of key input, character input, and pasting

Tests that involve screen operations actually send input to the desktop and use the clipboard.

### Live Environment Verification

`Test-SystemLive.ps1` uses the self-contained build deployed to `Work` and verifies its operation through the Windows PC's own Tailscale IPv4 address.

If another instance of the same WinCon executable is already running, the test is aborted.

`Test-MuseApi.ps1` is used while WinCon is running.

### Post-Installation Checks

Manually verify the following items in the live environment after the initial installation:

- Restriction of allowed sources by Tailscale ACLs
- Rejection of connections from devices that are not allowed

## License

WinCon is released under the MIT License.

For third-party license information, see the `Licenses` folder.
