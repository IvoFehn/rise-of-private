![Rise of Private](./media/header.jpg)

![Reference client 1.1.12.20](./media/version.svg)
  ![.NET 8](./media/platform.svg)
  ![PostgreSQL 18](./media/runtime.svg)
  ![Local demo tested](./media/demo.svg)

> ### [🌐 Rise of Web ↗](https://github.com/IvoFehn/rise-of-web)
> Open the companion web client to see the city screen and follow the browser tests.
>
> [📋 See companion features](https://github.com/IvoFehn/rise-of-web#features) · [🚀 Setup guide](https://github.com/IvoFehn/rise-of-web#start) · [🧪 Test coverage](https://github.com/IvoFehn/rise-of-web#checks)

[🚀 Quick start](#start) · [📋 Features](#features) · [📡 Native protocol](#protocol) · [🧪 Tests](#checks)

## 🏰 Rise of Private

**What does a web app need from its own server?** I built Rise of Private alongside Rise of Web to learn how a native app could move to the browser. My first test was simple. Upgrade a town hall, restart the server and see if the same player gets the same city back.

> 🎓 **Learning project** · The local demo runs in Chrome on Windows without a game installation.
>
> 🎯 **Reference client** · Rise of Kingdoms for Windows `1.1.12.20`. Full compatibility is a work in progress. Other versions remain untested.

<a id="protocol"></a>

## 📡 Native game protocol

**The Lua client and server implement the same binary game protocol for Windows version `1.1.12.20`.** In TCP mode, the browser builds the game messages and the server reads them directly. A local relay carries the bytes between WebSocket and TCP without translating the game messages.

```text
Browser worker  ⇄  WebSocket  ⇄  Local relay  ⇄  TCP  ⇄  Server
```

| Path | What travels over it | Verification |
| --- | --- | --- |
| 🎮 Game gateway | Native binary frames with protobuf payloads | Code reviewed. A full login and gameplay session through the relay remains open. |
| 🧪 Mock gateway | The same frame format, handled inside Node.js | Local startup and shutdown tested. |
| 🏙️ Browser demo | HTTP requests and JSON responses | Chrome test passed with two accounts and a host restart. |

On the server, `NativeGatewayFraming.cs` reads frame boundaries and `VersionedProtocolAdapter.cs` handles the message envelope. The HTTP demo uses `LocalWeb.cs` instead.

<a id="features"></a>

## ⚔️ Feature status

### 🏰 Local server features

| Feature | Status | What the server handles |
| --- | --- | --- |
| 🗄️ Database setup | ✅ Supported | The launcher creates an isolated PostgreSQL cluster for accounts and a SQLite file for city progress. |
| 🔐 Accounts | ✅ Supported | Register, sign in and sign out. The server uses the signed-in account to select the city for each action. |
| 🌾 Gathering | ✅ Supported | Each successful gathering action adds 50 food and increments the city's gathering count. |
| 🏛️ Construction | ✅ Supported | The server checks both resources before it upgrades the town hall. The first upgrade spends 100 food and 30 stone. |
| 💾 City saves | ✅ Supported | The browser test checks separate starting balances for two players and restores the first player's upgraded city after a host restart. |

<details>
<summary>📊 See the exact balances from the Chrome test</summary>

| Checkpoint | Town hall | Food | Stone |
| --- | ---: | ---: | ---: |
| First player signs in | 1 | 500 | 100 |
| Gather once | 1 | 550 | 100 |
| Upgrade and reload | 2 | 450 | 70 |
| Second player signs in | 1 | 500 | 100 |
| First player returns after host restart | 2 | 450 | 70 |

The restarted host reuses both databases during the test session. A new launcher session starts with empty databases.

</details>

### 🚧 Work in progress

| Feature | Status | What remains |
| --- | --- | --- |
| 💬 Chat media | 🟡 Partial | 64 in-memory checks cover file types, image dimensions, checksums and upload limits. Sending and receiving media between live clients still needs a test. |
| 🔌 Lua client login | 🚧 WIP | The demo signs in over HTTP. Login through the Rise of Web gateway and the game protocol still needs verification. |
| 🖥️ Native client | 🚧 WIP | A fresh checkout needs local certificates, a matching schema and feature rules before a full Windows client session can run. |

### 🧰 What happens when you click

| Browser action | Local route | Server behavior |
| --- | --- | --- |
| 🔑 Register | `POST /register` | Check the account name and password rules. A name already in use fails even with different capitalization. |
| 🏠 Sign in | `POST /login` | Verify the account, load its city or create a level 1 town hall, then start a local session. |
| 🔄 Reload | `GET /city` | Read the signed-in player's current balances and town hall level without repeating the last action. |
| 🌾 Gather | `POST /gather` | Add 50 food to the current city and record the action. The demo uses a single field. |
| 🏗️ Upgrade | `POST /upgrade` | Each level costs 100 food and 30 stone times the current level. If either balance falls short, the upgrade fails. |
| 🚪 Sign out | `POST /logout` | End the browser session while keeping city progress in the temporary database. |

### 🛠️ Additional server modules

These modules exist in the source tree. The local browser demo has no controls for them, and the latest Chrome run did not exercise them.

| System | Scope in the source | Still to verify |
| --- | --- | --- |
| 🪖 Troops and research | Training, troop tiers and technology research | Queue completion and progress after reconnecting |
| 🏥 Hospital | Wounded troops, healing rules and saved treatment state | Full battle-to-recovery flow |
| 🛡️ Alliances | Territory rules, member information and alliance technology | Changes visible to multiple connected players |
| 📯 Rallies | Create, join, advance or cancel a rally | Two players joining the same march |
| 👑 Kingdom events | Seasonal tasks, ranked rewards and shop limits | A complete season with multiple players |

See [🌐 Rise of Web · Browser features](https://github.com/IvoFehn/rise-of-web#features) for the corresponding client and single-player mock.

<a id="start"></a>

## 🚀 Quick start

Install the .NET 8 SDK, Python 3.11+ and PostgreSQL 18 tools on Windows. Place [Rise of Web](https://github.com/IvoFehn/rise-of-web) in a sibling folder named `rise-of-web`, or pass its path with `--web`. The demo needs no game installation.

Run these commands in PowerShell from the server repository root. Adjust the PostgreSQL path if needed.

```powershell
dotnet build src/Rok.ScoutFeature -c Release
python tools/local_web.py --pg-bin "C:\Program Files\PostgreSQL\18\bin"
```

Open the local address the launcher prints in Chrome. Create a disposable account, sign in and gather food. After upgrading the town hall, reload the page to check your progress.

> ⏳ **Temporary storage**
>
> The launcher creates its own PostgreSQL cluster and SQLite database. A manual session lasts up to 30 minutes. On normal exit the launcher deletes both databases, including accounts and cities.

<a id="checks"></a>

## 🧪 Tests

<details>
<summary>🌐 Browser login, city actions and restart</summary>

Install Google Chrome and Node.js 22.14+. Run `npm install --no-save --package-lock=false playwright` in the web client directory. Then run the test from the server directory after building Release.

```powershell
python tools/local_web.py --pg-bin "C:\Program Files\PostgreSQL\18\bin" --test
```

The test creates two accounts and restarts the server with the same temporary databases. It signs back in and checks that the first city still has a level 2 town hall, 450 food and 70 stone.

For an independent importer check, install the web client's Python requirements and append `--sample-client "path to game" --archive scriptable_1112.lb`. The launcher imports one archive twice to check reuse. The demo itself uses no imported assets.

</details>

<details>
<summary>💬 Chat media checks without a database</summary>

```sh
dotnet src/Rok.ScoutFeature/bin/Release/net8.0/Rok.ScoutFeature.dll --local-chat-media-check
```

This checks the media component in memory without starting a network listener.

</details>

<details>
<summary>🛠️ Native client requirements</summary>

The launcher starts the local browser mode only. A native session also needs a matching protocol schema, feature rules, local certificates and a provisioned PostgreSQL database. Keep `ROK_NATIVE_POSTGRES_CONNECTION` and `ROK_PROTOCOL_SCHEMA_PATH` in your private environment. Some diagnostics assume a sibling `ROK_Local_Test` directory. This checkout omits profile provisioning and the original Windows launcher.

</details>

---

📜 Unofficial learning project. Keep the server on loopback and credentials out of Git. [Third-party notices](NOTICE.md)

### [🌐 Rise of Web →](https://github.com/IvoFehn/rise-of-web)

[📡 Compare protocol support](https://github.com/IvoFehn/rise-of-web#protocol) · [🚀 Set up the companion project](https://github.com/IvoFehn/rise-of-web#start)
