<div align="center">

<img src="assets/logo.png" alt="Mint" width="160" />

# Mint

**Local private server for NTE: Neverness To Everness with GM Tools for Windows**

[![Release](https://img.shields.io/github/v/release/jhon1466/Mint?style=for-the-badge&color=14b8a6&label=release)](https://github.com/jhon1466/Mint/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/jhon1466/Mint/total?style=for-the-badge&color=52525b)](https://github.com/jhon1466/Mint/releases)
[![Last commit](https://img.shields.io/github/last-commit/jhon1466/Mint?style=for-the-badge&color=a3a3a3)](https://github.com/jhon1466/Mint/commits)

![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-server-239120?style=for-the-badge)
![SQLite](https://img.shields.io/badge/SQLite-local-003B57?style=for-the-badge&logo=sqlite&logoColor=white)
![Rust](https://img.shields.io/badge/Rust-Tauri-B7410E?style=for-the-badge&logo=rust&logoColor=white)
![NTE](https://img.shields.io/badge/NTE-1.6.4-14b8a6?style=for-the-badge)
![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=for-the-badge)

<a href="https://github.com/jhon1466/Mint/releases/latest"><img src="https://img.shields.io/badge/Download%20Mint%20GM%20Tools-14b8a6?style=for-the-badge&logo=github&logoColor=white" alt="Download Mint GM Tools" /></a>
<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/Join%20Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white" alt="Discord" /></a>
<a href="https://ko-fi.com/jhon1466"><img src="https://img.shields.io/badge/Support%20me%20on%20Ko--fi-FF5E5B?style=for-the-badge&logo=ko-fi&logoColor=white" alt="Support me on Ko-fi" /></a>

[Español](README.md) · **English** · [中文](README.zh.md) · [日本語](README.ja.md)

</div>

> **Mint is free and non-commercial.** If someone sold it to you, you were scammed: ask for a refund and report the seller. This repository is the only official download.

> **Only the HD edition of the game is supported, not UHD.** In the official launcher, choose and install **HD** before using Mint. They are two separate downloads, and Mint is built and tested with HD only.

---

## 💬 Community

<div align="center">

<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/Discord-Join%20Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white&labelColor=404EED" alt="Discord" height="40" /></a>

Questions, bugs or ideas? Join the **Discord server** for news, bug reports and installation help.

</div>

---

Private server for **NTE: Neverness To Everness** to play solo on your own PC (global Windows client **1.6.4**), written in C# (.NET 8) with SQLite. Your saves stay on your computer.

> Non-profit project made for education and preservation. Not affiliated with Hotta Studio, Perfect World or any publisher of the game. **The game is not included**: you need your own installed client. The repository does contain data tables and icons extracted from the client; they belong to their owners and are not covered by Mint's license. Use it at your own risk.

> **Work in progress.** Some systems are missing and there will be bugs. Read [Status](#status) before installing.

---

## What you can do

- **Play the story** from the prologue, with its cutscenes, trial characters and map changes, plus side and character quests. 233 quests have all their steps implemented.
- **Use 29 characters**, with up to 6 teams, awakenings, weapons, modules, outfits, and bonds with gifts.
- **Explore the city**: towers and phone booths for fast travel, chests, map pickups, anomalies and world bosses.
- **Drive**: buy cars and motorbikes, call them on the street, repair them and enter races.
- **Live in the city**: buy a house, place furniture and invite characters. There is also an amusement park, shops and the Tycoon level.
- **Earn rewards**: gacha, mail, achievements, daily tasks, the guide and the free pass.
- **Go at your own pace**: start from zero, or use GM Tools to give yourself characters, items and levels.

Everything is saved on your PC. Some parts still have bugs: [Status](#status) lists what has been seen working and what has not.

---

## Recommended setup: Mint GM Tools

You do not need .NET, Rust or Node, and there is nothing to compile. The app is available in Spanish, English, Chinese, Japanese and Korean.

1. Download `Mint-GM-Tools.exe` from the [latest release](https://github.com/jhon1466/Mint/releases/latest) and open it. It asks for administrator rights because it needs the `hosts` file and port 443.
2. In **Server**, press **Check for updates** to install the server.
3. Check the **game folder**, choose a **save** and press **Start Mint**.
4. Press **Launch game**, and the official launcher will open. Choose the **HD** edition, log in with your usual account (for example, with Google) and enter.

| Save | How it starts |
|---|---|
| Story | From the prologue |
| New account without prologue | Level 1, no prologue |
| Classic | Everything unlocked |

Mint **does not modify game files**. While it runs, it adds a few lines marked `# Mint` to the Windows `hosts` file and removes them when stopped. To go back to the official server, stop Mint and open the game normally.

---

## Launcher and login

**Why does it open with the official launcher?** Because it logs you in and starts the game. Mint does not replace it: it only makes the game enter the server on your PC. Start Mint **before** the game; if Mint is off, you will enter the official server.

**Which account do I use?** Your own NTE account, with your usual method, such as Google. Mint has no sign-up of its own.

- **Your password never goes through Mint**: you type it on the official page. When you enter, the game sends Mint your UID and a temporary session key; Mint uses the UID to find your save and does not store the key.
- **Your save is separate**: what you do in Mint stays on your PC and does not change your official progress. Logging in with another account starts another save.
- **There is a risk**: the official service sees that login, and the game still runs its anti-cheat. Nobody can guarantee there will be no penalties; if that worries you, use a secondary account.

---

## What GM Tools does

- **Server**: installs, updates, starts and stops Mint, opens the game and shows the logs. Accounts are backed up before updating.
- **Give and upgrade**: characters, weapons, items, outfits and vehicles, with search and icons. If you are playing, they arrive right away.
- **Progress**: account level, character level, breakthrough and awakening, and teleports.
- **Teams and builds**: set up a full build, organise teams, assign weapons and modules, and work out which materials you still need.
- **Bonds and tier list**: check your bond with each character and make your own ranking.
- **Languages**: Spanish, English, Chinese, Japanese and Korean. The server and GM Tools update themselves.
- **Accounts**: inventory, stuck quests, and account deletion with a backup.

---

## Requirements

| Requirement | Details |
|---|---|
| System | 64-bit Windows 10 or 11, with administrator rights |
| Game | NTE global for PC **1.6.4**, **HD** edition (`hd` folder). **UHD is not supported**, and other versions may fail to enter |
| Account | A real NTE account. Login is the official one, so you need an internet connection |
| Free ports | TCP 443, 18080, 30031 and 30040; UDP 30130 |

---

## Status

Mint changes almost every day. Each version passes 26 groups of automatic checks before it is published.

### Seen working in the game

- [x] Entering the world, moving and switching characters with keys 1-4
- [x] Prologue, first story chapters and map changes
- [x] Combat, skill cooldowns and ultimates
- [x] Several teams, and choosing or changing awakenings
- [x] Gacha and its board
- [x] Travelling from the map to towers and phone booths
- [x] Guarded chests and anomalies with their rewards
- [x] World boss: the whale, with its reward
- [x] Motorbikes and cars: calling and driving them
- [x] Pukaland park: haunted house, shooting range and carousel
- [x] Gifts to characters, selfie mode and drone
- [x] GM Tools: items you are given count as earned by playing

### Implemented, not yet fully confirmed in the game

- [ ] Houses: furniture, comfort, guests and their actions; aquarium
- [ ] Character, weapon and module upgrades
- [ ] Shops, mail, achievements, dailies, guide and free pass
- [ ] Races, taxi, deliveries, repairs and garage
- [ ] Tycoon, your own shop and fishing
- [ ] Dungeons, weekly bosses, the abyss and the other world bosses
- [ ] The other Pukaland rides and the claw machine
- [ ] Character lessons and limited-time events

### Not working yet

- [ ] Final tower, divination, bank robbery, volleyball and auctions
- [ ] Many city minigames and seasonal events
- [ ] Some unique skills of 10 characters, such as Nanally's aimed shot
- [ ] Showing vehicles at home
- [ ] Some enemies may be invisible and some quests may get stuck
- [ ] Multiplayer: Mint is for one person
- [ ] Real-money purchases and the paid pass: these will not be added

Found a bug? Tell us on [Discord](https://discord.gg/sfPVdxpv98): many fixes come from what players report.

---

## Build it yourself

You need [Git](https://git-scm.com/) and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/jhon1466/Mint.git
cd Mint
powershell -ExecutionPolicy Bypass -File scripts\start-mint.ps1
```

The script asks for administrator rights, builds, starts the server and opens the game launcher. Stop it with `Ctrl+C`.

| Option | Purpose |
|---|---|
| `-GameRoot "D:\Games\Neverness To Everness"` | Use another game folder |
| `-SkipPrologue` | Use the new account without the prologue |
| `-OldAccount` | Use the account with everything unlocked |
| `-NoLaunch` | Start Mint without opening the game |

Building GM Tools also needs [Node.js](https://nodejs.org/) and [Rust](https://rustup.rs): see [`gm-tools/README.md`](gm-tools/README.md) (Spanish). Do not use GM Tools and the script at the same time.

---

## Structure

| Folder | Contents |
|---|---|
| `src/Mint.GameServer/` | Login, world, game systems and GM API |
| `src/Mint.SdkServer/` | Server list |
| `src/Mint.Protocol/` | Network message formats |
| `src/Mint.Database/` | Accounts in SQLite |
| `gm-tools/` | Mint GM Tools (Tauri, Astro and SolidJS) |
| `tools/Mint.Launcher/` | Connection between the game and Mint |
| `scripts/` | Start, install and packaging |

---

## Common problems

- **I have the UHD edition**: it is not supported. Install HD from the official launcher and start it from there.
- **Reaches 100% and returns to the start**: check that the game is version 1.6.4 and that Mint is up to date. If it continues, report it with the logs.
- **"Puertos en uso" (ports in use)**: close `start-mint.ps1` or any other program using port 443.
- **"Ahí no está NTEGlobalLauncher.exe"**: choose the folder that contains that file.
- **The official game does not connect after a crash**: open GM Tools again; it removes the `# Mint` lines from the `hosts` file.
- **Where are my saves**: in `%LOCALAPPDATA%\MintServer\data`; backups are in `%LOCALAPPDATA%\MintServer\backups`.

To report a bug on [Discord](https://discord.gg/sfPVdxpv98), say what you were doing and attach the matching part of the log. **Check it first**: do not post account or session data.

---

## License

[PolyForm Noncommercial 1.0.0](LICENSE): free to use, copy and modify for non-commercial purposes; **selling it** or access to it is not permitted. It does not cover game material.
