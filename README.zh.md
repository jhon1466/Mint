<div align="center">

<img src="assets/logo.png" alt="Mint" width="160" />

# Mint

**《异环》(NTE: Neverness To Everness) 本地私人服务器，附带 Windows 版 GM Tools**

[![Release](https://img.shields.io/github/v/release/jhon1466/Mint?style=for-the-badge&color=14b8a6&label=release)](https://github.com/jhon1466/Mint/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/jhon1466/Mint/total?style=for-the-badge&color=52525b)](https://github.com/jhon1466/Mint/releases)
[![Last commit](https://img.shields.io/github/last-commit/jhon1466/Mint?style=for-the-badge&color=a3a3a3)](https://github.com/jhon1466/Mint/commits)

![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-server-239120?style=for-the-badge)
![SQLite](https://img.shields.io/badge/SQLite-local-003B57?style=for-the-badge&logo=sqlite&logoColor=white)
![Rust](https://img.shields.io/badge/Rust-Tauri-B7410E?style=for-the-badge&logo=rust&logoColor=white)
![NTE](https://img.shields.io/badge/NTE-1.6.0-14b8a6?style=for-the-badge)
![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=for-the-badge)

<a href="https://github.com/jhon1466/Mint/releases/latest"><img src="https://img.shields.io/badge/%E4%B8%8B%E8%BD%BD%20Mint%20GM%20Tools-14b8a6?style=for-the-badge&logo=github&logoColor=white" alt="下载 Mint GM Tools" /></a>
<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/%E5%8A%A0%E5%85%A5%20Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white" alt="Discord" /></a>
<a href="https://ko-fi.com/jhon1466"><img src="https://img.shields.io/badge/%E5%9C%A8%20Ko--fi%20%E6%94%AF%E6%8C%81%E6%88%91-FF5E5B?style=for-the-badge&logo=ko-fi&logoColor=white" alt="在 Ko-fi 支持我" /></a>

[Español](README.md) · [English](README.en.md) · **中文** · [日本語](README.ja.md)

</div>

> **Mint 免费且非商业。** 如果有人向你出售它，你被骗了：请申请退款并举报卖家。本仓库是唯一的官方下载渠道。

> **仅支持游戏的 HD 版本，不支持 UHD 版本。** 使用 Mint 前，请在官方启动器中选择并安装 **HD** 版本。两者是不同的下载内容，Mint 只针对 HD 版本开发和测试。

---

## 💬 社区

<div align="center">

<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/Discord-%E5%8A%A0%E5%85%A5%20Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white&labelColor=404EED" alt="Discord" height="40" /></a>

有问题、错误或建议？加入 **Discord 服务器**：发布更新消息、反馈错误并获得安装帮助。

</div>

---

**NTE: Neverness To Everness** 的私人服务器，供你在自己的电脑上单人游玩（Windows 国际服客户端 **1.6.0**），使用 C# (.NET 8) 和 SQLite 编写。存档保存在你的电脑上。

> 本项目不以营利为目的，仅用于学习和保存。与 Hotta Studio、完美世界或任何游戏发行商无关。**不包含游戏本体**：你需要自行安装客户端。仓库包含从客户端提取的数据表和图标，其权利归原所有者，不在 Mint 许可证范围内。使用风险自负。

> **开发中。** 部分系统尚未实现，也会有错误。安装前请阅读[状态](#状态)。

---

## 推荐安装方式：Mint GM Tools

无需安装 .NET、Rust 或 Node，也无需编译。程序界面为西班牙语。

1. 从[最新版本](https://github.com/jhon1466/Mint/releases/latest)下载并打开 `Mint-GM-Tools.exe`。它需要管理员权限，因为要使用 `hosts` 文件和 443 端口。
2. 在 **Servidor** 中点击 **Buscar actualizaciones** 安装服务器。
3. 检查**游戏文件夹**，选择**存档**（Partida），点击 **Iniciar Mint**。
4. 点击 **Abrir el juego**，会打开官方启动器。选择 **HD** 版本，用你平时的账号登录（例如 Google），然后进入游戏。

| 存档 | 起点 |
|---|---|
| Historia | 从序章开始 |
| Cuenta nueva sin prólogo | 1 级，无序章 |
| La de siempre | 全部解锁 |

Mint **不修改游戏文件**。运行期间，它会在 Windows 的 `hosts` 文件中加入几行带 `# Mint` 标记的内容，停止时自动删除。要回到官方服务器，请停止 Mint 后正常打开游戏。

---

## 启动器与登录

**为什么要用官方启动器打开？** 因为登录和启动游戏都由它完成。Mint 不会取代它，只是让游戏进入你电脑上的服务器。请**先**启动 Mint 再打开游戏；如果 Mint 没有运行，你会进入官方服务器。

**用哪个账号？** 用你自己的 NTE 账号，按平时的方式登录，例如 Google。Mint 没有自己的注册功能。

- **密码不会经过 Mint**：你是在官方页面输入密码的。进入游戏时，游戏会把你的 UID 和一个临时会话密钥发给 Mint；Mint 用 UID 找到你的存档，不会保存该密钥。
- **存档是独立的**：你在 Mint 中的进度只保存在自己的电脑上，不会影响官方进度。换另一个账号登录会开始另一个存档。
- **存在风险**：官方服务能看到这次登录，游戏也仍在运行反作弊程序。无法保证不会受到处罚；如果担心，请使用小号。

---

## GM Tools 的功能

- **服务器**：安装、更新、启动和停止 Mint，打开游戏并显示日志。更新前会备份账号。
- **发放与提升**：角色、武器、物品、服装和载具，支持搜索和图标。游戏中会立即到账。
- **进度**：账号等级，角色等级、突破和觉醒，以及传送点。
- **账号**：背包、卡住的任务，以及带备份的账号删除。

---

## 系统要求

| 要求 | 说明 |
|---|---|
| 系统 | 64 位 Windows 10 或 11，需要管理员权限 |
| 游戏 | NTE 国际服 PC 版 **1.6.0**，**HD** 版本（`hd` 文件夹）。**不支持 UHD**，其他版本可能无法进入 |
| 账号 | 真实的 NTE 账号。登录使用官方服务，因此需要联网 |
| 空闲端口 | TCP 443、18080、30031、30040；UDP 30130 |

---

## 状态

### 已在游戏中确认
- [x] 进入世界和移动
- [x] 4 人队伍，用 1-4 键切换角色
- [x] 序章和最初的主线任务
- [x] 基础战斗和技能冷却

### 已实现，尚未在游戏中确认
- [ ] 角色、武器和模块提升
- [ ] 抽取、商店、邮件、成就、每日任务、指南和免费通行证
- [ ] 载具、出租车、配送和竞速
- [ ] 房屋、水族箱、钓鱼和自营店铺
- [ ] 副本、每周首领和深渊
- [ ] 角色教学和限时活动

### 尚不可用
- [ ] 最终之塔、异常领域、占卜、抢银行、排球和拍卖
- [ ] 许多城市小游戏和季节活动
- [ ] 部分敌人不可见，部分任务可能卡住
- [ ] 多人游戏：Mint 仅供一人使用
- [ ] 真实货币购买和付费通行证：不会添加

---

## 自行编译

需要 [Git](https://git-scm.com/) 和 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
git clone https://github.com/jhon1466/Mint.git
cd Mint
powershell -ExecutionPolicy Bypass -File scripts\start-mint.ps1
```

脚本会请求管理员权限、编译、启动服务器并打开游戏启动器。按 `Ctrl+C` 停止。

| 选项 | 用途 |
|---|---|
| `-GameRoot "D:\Games\Neverness To Everness"` | 指定其他游戏文件夹 |
| `-SkipPrologue` | 使用无序章的新账号 |
| `-OldAccount` | 使用全部解锁的账号 |
| `-NoLaunch` | 启动 Mint 但不打开游戏 |

编译 GM Tools 还需要 [Node.js](https://nodejs.org/) 和 [Rust](https://rustup.rs)：见 [`gm-tools/README.md`](gm-tools/README.md)（西班牙语）。请勿同时使用 GM Tools 和脚本。

---

## 目录结构

| 文件夹 | 内容 |
|---|---|
| `src/Mint.GameServer/` | 登录、世界、游戏系统和 GM API |
| `src/Mint.SdkServer/` | 服务器列表 |
| `src/Mint.Protocol/` | 网络消息格式 |
| `src/Mint.Database/` | SQLite 账号数据 |
| `gm-tools/` | Mint GM Tools（Tauri、Astro 和 SolidJS） |
| `tools/Mint.Launcher/` | 游戏与 Mint 的连接 |
| `scripts/` | 启动、安装和打包 |

---

## 常见问题

- **我安装的是 UHD 版本**：不支持。请在官方启动器中安装 HD 版本并从那里启动。
- **到 100% 后返回开始界面**：确认游戏版本为 1.6.0，且 Mint 为最新版本。若仍出现，请附上日志反馈。
- **“Puertos en uso”（端口被占用）**：关闭 `start-mint.ps1` 或其他使用 443 端口的程序。
- **“Ahí no está NTEGlobalLauncher.exe”**：选择包含该文件的文件夹。
- **异常关闭后官方游戏无法连接**：重新打开 GM Tools，它会清除 `hosts` 文件中的 `# Mint` 行。
- **存档位置**：`%LOCALAPPDATA%\MintServer\data`；备份位于 `%LOCALAPPDATA%\MintServer\backups`。

在 [Discord](https://discord.gg/sfPVdxpv98) 反馈错误时，请说明当时的操作并附上对应的日志。**请先检查内容**：不要公开账号或会话数据。

---

## 许可证

[PolyForm Noncommercial 1.0.0](LICENSE)：可为非商业目的自由使用、复制和修改；**禁止出售**本项目或其访问权限。不涵盖游戏素材。
