# Spire1Events 开发合同

> 2026-12-02 宿主基线补充：`v1.0.2` 已针对游戏宿主 **`v0.114.0`**（`sts2.dll` MVID `5ea39e07-070b-4c4e-a0a4-4ba0e29ff9a5`）重新编译；`NoteCardCodec` 与 `NoteWideCard` 现允许在跨局纸条槽解码作用域内忽略由增删其他模组引入的默认零值 `SavedSpireField` 与默认零/空值 `save_dict_*` 差异（同时对当前模型已有 C# 属性、非默认属性、未知卡/附魔与嵌套卡丢失保持 fail-closed，联机收包校验维持严格逐字节等价），并同步规范化嵌套 `SerializableCard` 与 `NoteForYourself.ContinueCore` 的 `offer.CardJson`。`min_game_version` 维持 `0.113.0`（沿用旧版本声明，**未在低于 `v0.114.0` 的旧宿主运行期实测 `[U]`**）。正文已统一至当前 `v0.114.0` 宿主基线，历史 `0.113.1` 构建命令路径仅标注为归档历史合同。

## 2026-11-17 用户澄清：七个具体事件，SpireHeart由 Act4Heart 提供

本工程的具体事件清单共七项：`Addict`、`BackToBasics`、`DrugDealer`、`FaceTrader`、`FountainOfCurseRemoval`、`NoteForYourself`、`SpireHeart`。前六个由本模组实现；第七项 `SpireHeart` 是第三幕末的心脏事件/钥匙检定入口，由用户已有的 Act4Heart 提供。本模组不实现第二份 Heart 事件，不重写三钥匙计数、钥匙门、第四幕入口或 Act4Heart 的同步与配置。

当前源码中的自有 `SpireHeart` 只保留旧档模型解析身份；旧的重复终局运行时已退役，不是第七项的有效实现。旧模型不再自动入池，预载、开始、初始选项和恢复入口均明确抛出同一退役错误，不替玩家选择转幕或胜利。这里只承诺旧 ID 与保存字段可解析，不承诺旧重复终局房间能继续游玩，也不把本次清理当作 Act4Heart 集成通过。六个自有普通事件仍须完成当前版本的玩法、资源、保存和多人验证；第七项只验收与 Act4Heart 的共存、路由和兼容清理。

本文件下文若称“六事件”，均指六个本模组自有普通事件；“七个具体事件”指六个自有事件加 Act4Heart 提供的 `SpireHeart`。

### 资源导入与导出边界（2026-11-17 资源票实施记录）

- `tools/import-event-art.prepare.ps1`、`tools/import-event-art.java`、`tools/import-event-art.ps1` 与 `tools/import-event-art.manifest.json` 统一为 v2：只导入六个普通事件图、JAX 卡图、MutagenicStrength 三图、flex 两图与三条普通音频；power/card atlas 只用于裁剪与页校验，不进入包。旧 Heart atlas/skeleton/page/audio 不再属于导入合同，Spine 版本门已移除；`tools/import-event-art.spine.ps1` 已退役并由主会话删除，不再作为生产步骤，也不得写入包或 stage。旧 v1 prepare/import/atlas 回执没有兼容读取路径，stage 必须全新。
- 旧 Heart 素材与 `scenes/events/custom/spire1-spire_heart.tscn` 仍按原路径保留为历史实验证据，不删除/不移动、也不改场景内容；但 `BasicExport` 明确排除该场景、`Spire1Events/images/npcs/heart/*`、Heart 拍点音频与 `events-{four,note,heart}.json` 片段。`events.json` 中的旧 Heart 解析/翻译键保留。旧场景的 `ext_resource` 指向已移除的 `HeartEventLayout.cs` 时，直接打开 canonical Godot 工程可能出现过时场景诊断；这是预期残留，不授予 canonical 工程扫描/导入通过，唯一支持路径是下述隔离入口在导入前排除 Heart 闭包。
- 唯一新生产入口为 `tools/Export-Spire1EventsResources.ps1`：主会话传 `-EngineExe`（当前已核 `MegaDot_v4.5.1-stable_mono_win64_console.exe`）与全新 `-WorkRoot`；从 canonical `mod/` 按精确白名单复制到 `WorkRoot/project`，按规则排除 Heart/场景/片段/C#/`.godot`/构建产物，未知资源直接失败；`APPDATA`、`LOCALAPPDATA`、`TEMP`、`TMP`、`USERPROFILE` 等隔离在 WorkRoot；只执行一次 import 和一次 `--export-pack BasicExport`，按退出码判失败且不重试；不构建游戏/模组 C#（脚本只用 `Add-Type` 编译一个局部进程 helper）、不发布、不部署、不启动游戏。缺失 export templates 或 .NET SDK 时只报真实需求，不使用快速 packer 回退。
- PCK 负控/正控：同一脚本的 PCK 目录读取器要求包内没有 Heart 场景/原图/导入 `.ctex`/音频/片段或 C#/二进制，并要求 post-import `.import` 的 `dest_files` 与语言 JSON 全部在包内；期望集合由当前 stage 派生，不写死数量。已知正控在独立 control WorkRoot 复回真实 Heart 图片、音频和 `eng/events-heart.json`，另加 `heart-sentinel.json`；实际 `-VerifyPckOnly` 已因六个具名条目返回 exit 1，干净生产包返回 exit 0，另一独立读取器得到相同结论。该控制不包含旧场景或 Spine 全闭包，也不进入生产或发布。导出回执中的 `RuntimeValidated` 仍为 `false`；后续单独的原生资源消费只验证纹理解码、音频时长元数据与 JSON 字节，不证明游戏加载或画面。

本工程是独立的一代事件模组，当前构建/验收宿主为 Slay the Spire 2 **`v0.114.0`**（与顶栏基线及 `mod/Spire1Events.csproj` 一致；历史设计合同基线曾为 `0.113.1`），唯一硬依赖为 BaseLib 3.4.8。不引用 Spire1、Forms、Watcher、AFTP 或 Act4Heart 程序集。当前交付清单有七个具体事件：前六个走普通事件池，`SpireHeart` 不进入普通事件池，由 Act4Heart 提供。本包保留 `Spire1Events.Events.SpireHeart` 仅供旧档解析，不再交付自有 `HeartEnding` 或第二套钥匙、转幕、结局协议；不得新增别名/shim或第二个兼容包。事件、JAX 和 MutagenicStrength 保留已有 `SPIRE1-*` ModelId；失力状态保留 `SPIRE1_EVENTS-MUTAGENIC_STRENGTH_LOSS_POWER`。两包同装时必须使用不重复接管 Act4Heart 的版本。

普通事件默认开启。`EnableEventsNextRun` 只影响之后开始的新局；模型始终注册以供旧档解析。旧配置项 `EnableLegacyEndingNextRun` 已移除；旧存档的 `EventRunSnapshot.LegacyEndingEnabled` 保存字段与捕获值保留，但不再驱动运行时，新局固定记录 `false`。普通事件开关在新局开始时锁存，随存档保存，并在多人新局使用房主设置。无 Spire1 时，除可选的 FaceTrader 五脸整合外，其余五个普通事件不依赖该包；**FaceTrader 的换脸内容是可选整合**，必须有当前 Spire1 注册的五个精确遗物 ID，且它们均通过该局遗物门控，事件才有资格出现。缺任一脸不会假发 Circlet；仅玩家已持有全部五脸时才用 Circlet 收尾。第三幕末 `SpireHeart`、三钥匙检定和第四幕入口由 Act4Heart 管理，不由本模组开关控制。

恢复不带本模组快照的旧档时，事件默认开启，历史终局标记默认为 `false`；带快照的旧档保留其原始历史标记值，不把旧 `true` 改写为 `false` 来冒充兼容。该标记没有终局运行时消费者；遇到旧重复终局房间仍明确拒绝继续。带快照的存档在多人规范化返回后保留原来的 `IsCustomGame`。无快照的宿主存档不因规范化凭空获得快照。

入口在加载本地化或配置之前注册 Note 局收据和 Addict 玩家遗物袋的存档扩展；两者必须在宿主构造对应 JSON 元数据前完成注册。注册失败应直接暴露错误，不能继续使用无法恢复的存档。

旧 Spire1 的 Flex 在双包共存时与事件遗物共享失力状态，单独安装时使用旧 FlexPower。旧包的力量门控在可识别宿主调用点时为每次 Flex 命令签发一次性身份，保留护身符和正常状态钩子；若宿主调用点或补丁安装不匹配，旧包维持既有门控行为，此时局中切换力量开关的跨 await 锁存尚不能保证。完整中央门控和 fallback、双包和单包都需要实际消费验证。

## 注册与玩家路径

- 注册由宿主模型发现和 BaseLib 构造器完成；`MainFile.Initialize` 仅初始化保存扩展、本地化、设置、脚本和本程序集 Harmony 补丁，不再逐个手工登记事件。`LegacyEvent.ResolveActs` 在 `ModelDb.InitIds` 后按所有已注册幕的 `Index` 解析原版/替代幕；不以旧“六个自有事件”列表或固定 AFTP 程序集引用登记。
- 第 2 幕（`Index == 1`，含 AFTP 替代幕）：Addict 的付 85 金/抢夺/离开，BackToBasics 的删 1 张/升级基本打击防御，DrugDealer 的 JAX/变化 2 张/突变剂，均经各自生产命令与宿主结算页继续；不足金币、无合格牌等仍按实现锁定或结束，不以空奖励代替。
- 共享池：Fountain 在任一玩家有合格诅咒时可出现，无合格诅咒的玩家饮用项锁定；FaceTrader 在五脸整合有效时走 Continue → Touch/Trade/Leave → 结果/离开。Trade 只从未持有五脸均匀抽取。Spire1 的一代幕纯净性过滤只能剥离 **宿主程序集** 的 shared event，不能把 BaseLib 追加的本包 FaceTrader/Fountain 当成二代事件移除。
- NoteForYourself 在前 3 幕、非 Daily 且升阶 < 15 的局可出现；Continue 后进入现有的本地槽/选择/跨局交换协议。槽损坏、未决事务或缺模型在实际交互内按生产实现阻断，不作为各端不同的本地事件池谓词。本票不重写纸条协议，也不把静态路由当存档验收。
- 结局不进 `?` 池。第三幕末的 `SpireHeart`、三钥匙检定、心脏门和第四幕入口由 Act4Heart 独立提供。本模组已移除旧 `HeartEndingPatch` 及自有 `Sleep`/`ApproachDoor` 结局页，不再接管 `RunManager.EnterNextAct` 或 `WinRun`；旧 `SPIRE1-SPIRE_HEART` 只保留解析身份并拒绝预载、进入和恢复。当前生产清理已编译并完成源码独审，实际旧 ID/标记/拒绝消费者与 Act4Heart 共存仍须分别验收，不能据此声称完整游戏集成通过。Daily、Blitz、Dread、Custom 或其它不兼容末幕不应由本模组新增终局逻辑。


## 资源与美术

一代素材不提交进公开源码仓。`tools/import-event-art.ps1`（配合 `.prepare.ps1`、`.java` 与 v2 manifest）使用具名来源把六个普通事件图、JAX、MutagenicStrength 与三条普通音频导入 G 盘私有 staging，并从 power/card atlas 裁剪 flex 与 jax-small、核对页集合；power/card atlas 只用于裁剪与页校验，不进入包。导入失败或素材缺失不可使用二代替代图冒充还原。旧 Heart atlas/skeleton/page/audio 不属于该导入合同，`import-event-art.spine.ps1` 已退役。Act4Heart 的心脏场景和素材不属于本模组交付；本模组只保留自有代码、路径元数据与旧 Heart 历史证据。`.gitignore` 排除本工程图片和私有导入目录。

普通事件 PCK 导出预设 `BasicExport` 使用 Godot `all_resources`，显式包含语言 JSON，并排除 Heart 场景、`Spire1Events/images/npcs/heart/*`、Heart 拍点音频与三个事件 JSON 片段。快速 PCK 打包器没有经证明能导出所需资源，不能代替最终 Godot 资源包。实际导出由 `tools/Export-Spire1EventsResources.ps1` 在隔离 WorkRoot 准备并只执行资源导入与 pack 导出；真正的 `ResourceLoader`/画面验证仍由主会话执行，不以 PCK 生成代替。旧 `spire1-spire_heart.tscn` 和 Heart 私有素材保留为历史实验证据，原字节不删除/不移动，但不得随六个普通事件发布；`events-heart.json` 片段不交付。

普通事件的两个 owner 分别提供 `events-four.json`、`events-note.json` 片段；完整双语 `events.json` 必须在它们成稿后合并，拒绝重复键及缺失片段。历史 `events-heart.json` 不属于本次运行期翻译交付，不应重新接入。`cards.json`、`relics.json` 与设置翻译按原表名提供。

## 构建约束

工程不自动查找游戏安装，也没有复制到 mods 目录的构建目标。必须显式提供含当前 **`v0.114.0`** `sts2.dll` 和 `0Harmony.dll` 的 `Sts2DataDir`（见顶栏基线与 `mod/Spire1Events.csproj`）；无法解析时立即失败。`Alchyr.Sts2.BaseLib` 固定 3.4.8、`Alchyr.Sts2.ModAnalyzers` 固定 0.2.1。Godot SDK 固定 4.5.1；不要因旧 `0.113.0` / `0.113.1` build/consumer 通过而复用其宿主引用或 DLL。

最短当前 `v0.114.0` 宿主仅编译方案（由 Main/独立执行票运行；下方注释保留历史 `0.113.1` 归档合同路径以供追溯）：从只读当前安装或其已核实副本取 `Sts2DataDir`，在独占 G 目录使用已准备的隔离离线 feed/packages 与 TEMP/TMP/CLI/NuGet 环境，执行下列**仅编译**命令。先创建目录并核对当前 `release_info.json` 与具名 DLL 身份，不复制整个安装，不使用共享 AppData，不启动 Godot/游戏。

```powershell
$root = 'G:/omp works/Sts/sts2-spire1-events'
$work = 'G:/tmp/sts2-114-build/events-package-playable' # 归档历史 0.113.1 合同原示例路径：G:/tmp/sts2-113-20261116/events-package-playable/current1131-build-01
$data = 'G:/steam/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64'
# 由执行票预先建立 $work 及其隔离环境/离线依赖；不在本命令中安装或部署。
dotnet build "$root/mod/Spire1Events.csproj" -c Release -m:1 -nr:false `
  -p:Sts2DataDir="$data" -p:RestoreSources="$work/feed" `
  -p:NuGetPackageRoot="$work/packages/" -p:RestorePackagesPath="$work/packages/" `
  -p:BaseIntermediateOutputPath="$work/obj/" -p:MSBuildProjectExtensionsPath="$work/obj/" `
  -p:IntermediateOutputPath="$work/obj/Release/" -p:BaseOutputPath="$work/bin/" `
  -p:OutputPath="$work/bin/" -p:UseAppHost=false
```

`$work/packages` 只从具名已声明 nupkg 预种；同时把 `NUGET_PACKAGES` 指到该目录，`NUGET_HTTP_CACHE_PATH`、`DOTNET_CLI_HOME`、`APPDATA`、`LOCALAPPDATA`、`TEMP`、`TMP` 均隔离在 `$work`，关闭首次启动/遥测/开发证书生成。缺少依赖时明确失败，不改用未核实包。此入口没有 export/copy target，产物仍是 DLL 而非完整可玩资源包。六个普通事件不依赖自有场景；发布用 PCK 由 `tools/Export-Spire1EventsResources.ps1` 从 canonical 资源白名单准备、主会话在 G 盘私有 WorkRoot 执行，排除旧 Heart 闭包。之后核对资源路径、导入映射、内容哈希及实际读取，不使用旧 PCK 代替；PCK 清单通过不授予 `ResourceLoader` 或画面通过。

## 交付验证

主会话负责当前 **`v0.114.0`** 编译和真实消费者验证：检查新旧程序集的模型身份唯一性及 AssemblyRef；以 0/1/2 幕的原版与 AFTP 自定义幕核对事件路由，特别确认两包共存时 FaceTrader/Fountain 不被 Spire1 纯净性过滤误删；对开关开/关、运行中修改、旧档/新档及多人主客设置不一致分别检查实际池和 RNG。还需验证普通事件开关的保存/恢复/规范化、重入及异常时作用域复原；测试六个普通事件的完整分支、五脸获取后的消费、纸条跨局跨模式恢复。普通事件肖像和奖励图必须用实际宿主加载并经画面核验。七项清单中的 `SpireHeart` 由 Act4Heart 提供；本模组的退役实现须验证旧 ID 解析、旧标记值原样往返、旧配置键处理、五个宿主拒绝路径（四个 override）、普通事件正控与实际补丁清单。资源包导出/独立清单及原生资源消费是单独证据，不替代这些 C# 行为或 Act4Heart 共存。固定 `0.113.0` / `0.113.1` 的历史 PASS 只保留原有证据范围，不转授当前 `v0.114.0` 宿主或完整玩家路径。

本文件描述交付合同，不代表构建、PCK、游戏或多人测试已经通过。
