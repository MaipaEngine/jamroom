# Jamroom

Work on the same Unity project with your friends, at the same time.

- **Live scenes.** Move, create, delete, rename or edit objects and everyone sees it, before anyone saves. Works with components from any plugin.
- **Everything is shared.** Assets, scripts, plugins, packages and project settings. If it is in `Assets`, `Packages` or `ProjectSettings`, everybody gets it.
- **No limits.** No cap on people, files, file size or plugins, and no account. The project lives on your own computers, so your disk and connection are the only limits.
- **See each other.** Friends' cameras and selections show up in the Scene view, and you can jump to where someone is looking.

Unity 2022.3 or newer. Tested on 2022.3 and 6000.7, on macOS & Windows.

## Install

Everyone does this once per project:

1. Open **Window > Package Manager**
2. Press **+** and choose **Add package from git URL**
3. Paste `https://github.com/MaipaEngine/jamroom.git`

Unity needs [Git](https://git-scm.com) installed for this.

## Use

Open **Window > Jamroom** and enter your name.

**To host:** press **Host this project**, then **Copy invite code** and send it to your friends.

**To join:** open a project (an empty one is fine, ideally in the same Unity version), paste the code and press **Join**. You are asked what to do with files only you have.

### Friends outside your network

On the same Wi-Fi or LAN it just works. Over the internet, choose one:

- **[Tailscale](https://tailscale.com) or a similar VPN.** Easiest. Once everyone is in the same network, the invite code already contains the right address.
- **Port forwarding.** Forward TCP port 47800 on your router to your computer and enter your public address before hosting.
- **A server.** See [Always-on server](#always-on-server).

## Only play with people you trust

Editor scripts and plugins are shared and Unity runs them automatically. That means **anyone in your session can run code on your computer.** Treat an invite code like a password. **New code** in the window disconnects everyone and makes the old code useless.

Traffic is encrypted and authenticated (AES-256 and HMAC-SHA256) with a random key inside the invite code. Someone who records your traffic and later gets the code can decrypt the recording. The cryptography has not been independently reviewed.

Paid Asset Store content is often licensed per person. Jamroom shares it like any other file, so check that everyone who receives it is allowed to use it.

## What happens when...

| | |
|---|---|
| **two people edit the same object** | Edits merge per property. If both change the same property, the last change wins. |
| **two people edit the same script** | The first save wins. The other version is kept in `Library/Jamroom/Conflicts`. |
| **someone deletes a file** | It is deleted for everyone. The others keep a copy in `Library/Jamroom/Trash`. |
| **most of a project vanishes at once** | Nothing is deleted for others until you confirm it. |
| **someone saves a scene** | Everyone loads the new file, and newer edits are put back on top. This clears your undo history for the scene. |
| **you change a script** | Everyone's editor recompiles, like it would for your own change. |
| **you are in Play mode** | Changes wait until you stop. |
| **you lose the connection** | Keep working. Files are compared and merged when you are back. |
| **the host leaves** | Others can keep working and sync when the host returns. |

## Known limits

- Changes a plugin makes to existing objects without telling Unity's undo system, and lighting or render settings, are shared when the scene is saved instead of live.
- Terrain, painted tilemaps and other very large components are shared on save too.
- Scenes have to be saved inside `Assets` once before they are live.
- Scripts are synced as files when you save them. There is no shared text cursor.
- Packages installed from a folder on your disk (`file:` in `manifest.json`) only work for friends if the folder is inside the project.
- The host keeps a second copy of the project in `Library/Jamroom`, including replaced versions for seven days.
- Use one Unity version. Different versions rewrite each other's files.

Keep using version control or backups. Jamroom replaces neither.

## Always-on server

With the server, nobody's editor has to stay open. It needs the [.NET SDK](https://dotnet.microsoft.com/download) 8 or newer:

```bash
git clone https://github.com/MaipaEngine/jamroom.git
cd jamroom/Server~
dotnet run -c Release -- --data ~/jamroom-data --address your.server.address
```

It prints an invite code. The first person to join fills the empty server with their project, and everyone else waits until that is done. `--port` changes the port, and `--new-invite` replaces the code.

## How it works

The host orders all changes and stores files by content hash. Each editor compares its files with the host's version and the last version both agreed on, which tells "I changed it" from "they changed it" even after working offline.

Scene edits are captured from Unity's change events as property differences. The host keeps the ones that are not in the scene file yet, so people who join late see unsaved work.

| | |
|---|---|
| `Editor/Core` | Protocol, host and file sync. No Unity dependency. |
| `Editor` | Live scenes, presence and the window. |
| `Server~` | Standalone server around `Editor/Core`. |
| `Tests~` | Tests. Unity ignores folders ending in `~`. |

### Tests

```bash
dotnet run --project Tests~
```

```bash
python3 Tests~/Unity/run_e2e.py /path/to/Unity /path/to/empty/folder
```

The second one starts two real Unity editors and makes them work together.

## License

[MIT](LICENSE.md)
