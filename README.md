# 一代事件 / Spire1Events

将《杀戮尖塔 1》的 **6 个经典独立事件**连同配套奖励卡牌/遗物（`J.A.X.`、`Mutagenic Strength`）与中英双语本地化从 [Spire1](https://github.com/Twelve-eight/sts2-spire1) 拆出为独立模组，无需安装角色主体包即可游玩。

> **English**: Six standalone *Slay the Spire 1* classic events ported to *Slay the Spire 2* with full Chinese/English localization, usable independently of the Spire1 character mod.

- **Current Version**: `1.0.2`（built & verified against Slay the Spire 2 **`v0.114.0`**; `min_game_version: 0.113.0` is carried over from earlier releases and **has not been runtime-verified on pre-`0.114.0` hosts (`[U]`)** — players on older game builds should upgrade to `v0.114.0` if load issues occur; fixes *Note for Yourself* falsely reporting unavailable when other mods with default `SavedSpireField` / `save_dict_*` card properties are added or removed）
- **Steam Workshop**: [3846650436](https://steamcommunity.com/sharedfiles/filedetails/?id=3846650436)
- **Dependency**: [BaseLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3737335127) `>= 3.4.8`
- **Optional Companions**:
  - [杀戮尖塔一代角色 (Spire1)](https://github.com/Twelve-eight/sts2-spire1) — 启用变脸商人（Face Trader）五件面具遗物整合
  - [Act 4 Heart](https://steamcommunity.com/sharedfiles/filedetails/?id=3747537811) — 提供第三幕末尖塔之心事件与第四幕入口（本模组不实现第二套 Heart 终局）

## 包含事件 / Events Included

- **瘾君子（Addict）**：支付金币换取随机遗物或遭袭。
- **返璞归真（Back to Basics）**：移除 1 张卡牌或升级全部基础打击与防御。
- **药贩子（Drug Dealer）**：获取 `J.A.X.`、变化 2 张牌或获取遗物 `Mutagenic Strength`（突变力量）。
- **祛咒之泉（Fountain of Curse Removal）**：牌组含可移除诅咒时移除全部可移除诅咒。
- **留给自己的讯息（Note for Yourself）**：使用独立便条存档槽跨局保存并交换一张卡牌。
- **变脸商人（Face Trader）**：仅当检测到 Spire1 五件面具遗物已注册且允许时出现，否则自动隐藏。

> 说明 / Note：源码中保留的 `SPIRE1-SPIRE_HEART` 仅作旧档模型 ID 解析退役占位（`autoAdd: false`），不进入事件池，亦不替代 Act 4 Heart。**安装本模组（`Spire1Events`）时，停留在旧版 `SpireHeart` 房间的历史存档无法恢复**（进入/恢复会按退役契约显式拒绝，请勿尝试读档继续该旧房间）。With `Spire1Events` installed, legacy saves parked inside an old `SpireHeart` room cannot be resumed (the retired placeholder intentionally fails closed).

## 安装 / Installation

- **创意工坊**：订阅 [一代事件 (Spire1Events)](https://steamcommunity.com/sharedfiles/filedetails/?id=3846650436) 与 [BaseLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3737335127)。
- **手动安装**：从本仓库 [Releases](https://github.com/Twelve-eight/sts2-spire1-events/releases) 下载压缩包（**已内置完整可用的 `Spire1Events.pck` 资源包**），解压至 `<Slay the Spire 2>/mods/`，得到 `mods/Spire1Events/{Spire1Events.dll,Spire1Events.pck,Spire1Events.json}`（**请勿**同时启用工坊版与手动本地版）。

## 从源码构建 / Building from source

前置要求：**.NET 9 SDK** 与已安装的《杀戮尖塔 2》。本工程仅只读引用 `Sts2DataDir`，不会自动写入游戏 `mods/` 目录。

```bash
dotnet build mod/Spire1Events.csproj -c Release \
  -p:Sts2DataDir="<path-to-Slay-the-Spire-2>/data_sts2_windows_x86_64"
```

编译产物位于 `mod/.godot/mono/temp/bin/Release/Spire1Events.dll`。公开源码仓不包含原版一代美术素材，PCK 导出流程与完整开发契约见 [DEVELOP.md](DEVELOP.md)。
