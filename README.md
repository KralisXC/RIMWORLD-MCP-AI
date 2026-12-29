# rimcp_v3

RimWorld 1.7+ 的本地知识库 MCP：给写 Mod 的 AI 提供**可搜索、可核对、可读完整源码**的 C# / XML 资料。

- **完整源码是核心**：搜索结果只是入口，`rim_read_source` 返回完整类型反编译源码 / XML Def / Patch 原文，不截断。
- **混合 Waylith 知识库**：游戏逻辑（`Assembly-CSharp`）、Unity 兼容层（`UnityStubs`）、Waylith 引擎核心、RimWorld 宿主启动/渲染样例分别作为独立来源；默认走游戏 API，引擎直连接口按需查询。
- **Mod 代码也能查**：支持索引启用 Mod 的 DLL（反编译源码）与随 Mod 附带的原始 `.cs` 文件、嵌套类型，以及跨程序集的静态调用/继承/引用关系。
- **完全本机、无需 GPU**：使用 SQLite FTS5 + Mono.Cecil + ICSharpCode.Decompiler，不加载 embedding 模型；当前游戏完整混合包可在普通 16GB 核显笔记本上生成（峰值约 0.9 GB）。

> 本仓库不包含 RimWorld 游戏文件、反编译的游戏源码或任何 Mod 代码；这些内容由工具从你本机的游戏安装和 Mod 目录读取/生成。

## 环境要求

- Windows 10/11 x64
- .NET 8 SDK（构建工具本身；`dotnet build`）
- 已安装 RimWorld 1.7（开发时验证版本 `1.7.5041 rev1065`；游戏根目录含 `Assembly-CSharp.dll`、`Waylith.dll`、`UnityStubs.dll` 等）

## 构建

```powershell
dotnet build .\RimcpV3.slnx -c Release --nologo
# 产物：
# .\src\RimcpV3.Probe\bin\Release\net8.0\RimcpV3.Probe.exe
```

## 快速开始

### 1. 生成完整混合基础包

一条命令完成：读取游戏与启用 Mod 的 XML → 索引游戏/引擎/Mod 代码 → 内置反编译预热 → 合并跨程序集静态图。

```powershell
$exe = ".\src\RimcpV3.Probe\bin\Release\net8.0\RimcpV3.Probe.exe"
& $exe pack `
  --db ".\data\rimworld_base.db" `
  --overlay ".\data\rimworld_local.db" `
  --game "E:\SteamLibrary\steamapps\common\RimWorld" `
  --workshop "E:\SteamLibrary\steamapps\workshop\content\294100" `
  --include-engine --include-mod-code --include-nested --include-cross-graph `
  --out ".\data\hybrid_pack.json"
```

- `--mods-config` 缺省读取当前用户 RimWorld 配置；`--local-mods` 缺省为 `<game>\Mods`。
- 首次生成需要几分钟（最小夹具约 4 分钟、峰值约 880 MB；当前真实游戏+Mod 视数量增加）。后续日常查询为毫秒到秒级、内存约 100–200 MB。
- 分层模式下 `rimworld_base.db` 不被写入，类型源码预热全部进 `rimworld_local.db`；两者合计约 450–500 MB。
- 已有单独 `build` / `hydrate` 命令，见下文章节。

### 2. 启动 MCP stdio 服务

```powershell
& $exe mcp `
  --db ".\data\rimworld_base.db" `
  --overlay ".\data\rimworld_local.db" `
  --workspace ".\examples\workspace.current.json"
```

MCP 客户端配置（以支持 `mcpServers` 的客户端为例）：

```json
{
  "mcpServers": {
    "rimcp_v3": {
      "command": "E:\\path\\to\\rimcp_v3\\src\\RimcpV3.Probe\\bin\\Release\\net8.0\\RimcpV3.Probe.exe",
      "args": [
        "mcp",
        "--db", "E:\\path\\to\\rimcp_v3\\data\\rimworld_base.db",
        "--overlay", "E:\\path\\to\\rimcp_v3\\data\\rimworld_local.db",
        "--workspace", "E:\\path\\to\\rimcp_v3\\examples\\workspace.current.json"
      ]
    }
  }
}
```

### 3. 让 AI 加载 skill

[`skills/rimworld-modding/SKILL.md`](skills/rimworld-modding/SKILL.md) 是可直接加载的 AI skill，说明 8 个 MCP 工具怎么用、来源路由、混合 Waylith 的决策树、直接调用引擎的线程/清理/net10.0 约束与反模式。安装说明见 [`skills/README.md`](skills/README.md)。

## MCP 工具

| 工具 | 说明 |
|---|---|
| `rim_status` | 目录状态：游戏版本、符号/边数量、layered/overlay/workspace、索引来源 |
| `rim_sources` | 已索引来源（Mod、引擎、宿主）、LoadFolders 选择、XML 数量、告警 |
| `rim_search` | 搜索 C# 类型/成员、XML Def/Patch、Mod 源码；返回稳定 ref |
| `rim_read_source` | 读取完整源码：C# 成员返回完整所属类型；XML 返回完整块；Mod 原始 `.cs` 返回完整文件 |
| `rim_effective_def` | 静态有效 Def：XML Patch + `ParentName` 继承、父链、补丁记录与未支持项 |
| `rim_uses` | 符号的直接静态出向引用（calls / fields / types） |
| `rim_used_by` | 符号的直接静态入向引用 |
| `rim_inheritors` | 直接子类（`down`）或直接基类（`up`） |

`rim_search` 可按 `source` 限定来源；`kind` 支持 `csharp`、`xml`、`type`、`field`、`property`、`method`、`event`、`def`、`patch`。

## 混合 Waylith 模式

Waylith 是 RimWorld 1.7 的自研引擎（基于 BRUTAL，.NET 10）。`UnityStubs` 是 RimWorld/Mod 当前实际使用的 UnityEngine 托管实现，不是可直接跳过的一层旧壳。

**默认规则（由 skill 强制）：**

- 玩法、Def/XML、UI、对象模型、Harmony 补丁：使用 `game.assembly-csharp` + `game.unity-stubs`。
- 只有引擎级需求（自定义渲染 pass/后处理、GPU 纹理/Shader、Profiler/VRAM、专用 Jobs）才直接使用 `game.waylith`。
- AI 通过 MCP 先查 `game.waylith` / `game.rimworld-host` 的当前源码再写代码；`game.rimworld-host` 的 `RimWorldWaylith.Bootstrap`、`MapRenderFeature`、`WorldRenderFeature` 是直接接入参考样例。

## 来源、ref 与开关

| source id / ref 形式 | 内容 |
|---|---|
| `game.assembly-csharp`；`cs:Assembly-CSharp!Verse.ThingDef` | 游戏玩法逻辑（Verse / RimWorld / LudeonTK） |
| `game.unity-stubs`；`cs:UnityStubs!UnityEngine.GameObject` | UnityEngine API 的托管兼容实现 |
| `game.waylith`；`cs:Waylith!Waylith.Rendering.FrameRenderer` | Waylith 引擎核心（公开类型/成员） |
| `game.waylith-unitycompat`；`cs:Waylith.UnityCompat!Waylith.UnityCompat.UnityWorld` | UnityWorld 对象/生命周期实现 |
| `game.waylith-windowing` | 窗口/平台后端 |
| `game.rimworld-host`；`cs:RimWorld!RimWorldWaylith.Bootstrap` | 宿主启动与渲染特性样例（含内部样例类型） |
| `game.waylith-injection` / `game.waylith-prepatchercompat` | 补丁/兼容基础设施（不建议普通 Mod 直接调用） |
| Mod package id；`cs:<AssemblyName>!Ns.Outer/Inner` | Mod DLL 类型与嵌套类型（共享该 Mod 的 source id） |
| `src:<modSourceId>!Source/File.cs` | Mod 附带的原始 `.cs` 全文（`CsSourceFile`） |
| XML source id；`xml:<sourceId>!ThingDef:<defName>@<path>` | XML Def/Patch 原文与位置 |

`build` / `pack` 的可选索引开关（**都为显式开启，默认不改变旧行为**）：

- `--include-engine`：7 个引擎/宿主程序集作为独立 `game_engine` 来源。
- `--include-mod-code`：选中 Mod 的 `LoadFolders` 目录下 `Assemblies/*.dll` 与 `Source/**/*.cs`。
- `--include-nested`：递归索引嵌套类型。
- `--include-cross-graph`：在游戏、引擎、Mod DLL 间合并 `inherits/implements/calls/references` 静态边。
- `--include-mods id1,id2`：把未在 ModsConfig 启用的已发现 Mod 也收录（由 workspace 决定是否启用）。

## 工作区与本地增量

工作区决定启用哪些已收录来源与加载顺序，不重建基础包：

```json
{
  "name": "example-current",
  "activeMods": [
    "brrainz.harmony",
    "Ludeon.RimWorld",
    "Ludeon.RimWorld.Royalty",
    "Ludeon.RimWorld.Ideology",
    "Ludeon.RimWorld.Biotech",
    "Ludeon.RimWorld.Anomaly",
    "Ludeon.RimWorld.Odyssey",
    "erdelf.HumanoidAlienRaces",
    "Solaris.RatkinRaceMod",
    "Dubwise.DubsBadHygiene"
  ]
}
```

示例见 [`examples/workspace.current.json`](examples/workspace.current.json)。支持注释与尾逗号；未知源会明确报错。

常用命令：

```powershell
# 只看/搜索时指定工作区；显式 --source 可越过工作区查看停用来源
& $exe effective --db base.db --overlay local.db --workspace ws.json --def-type ThingDef --name Door
& $exe search    --db base.db --overlay local.db --workspace ws.json --query "FrameRenderer AddFeature" --source game.waylith

# 本地 Mod XML 增量更新（写入 overlay，不改 base）
& $exe update-mod --db base.db --overlay local.db --workspace ws.json --package-id <id> --game <RimWorld目录>

# 放弃某来源的本地修改，回退到基础包版本
& $exe revert-mod --db base.db --overlay local.db --package-id <id>

# 换入新的基础包：只替换 base，overlay 和本地更新保留
& $exe apply-base --db base.db --new-base new_base.db --overlay local.db --workspace ws.json
```

- 第一次更新某来源时，工具把该来源的基础快照复制进 overlay，之后修改/删除只发生在 overlay；base 文件不被写入。
- 换基础包后旧的游戏类型源码缓存会被清理，重新 `hydrate --from-dll <new game DLL>` 或 `pack` 即可恢复正文搜索。
- 本地更新目前针对 XML；Mod DLL/源码修改后重新 `build`/`pack`。
- 不传 `--overlay` 时仍可使用单库模式（旧行为）。

### 其他常用命令

```powershell
# 只建索引（不预热源码）；加 --include-engine 等开关按需扩展
& $exe build --db catalog.db --game <RimWorld目录> --workshop <创意工坊目录> `
  --include-engine --include-mod-code --include-nested --include-cross-graph

# 从 DLL 预热某个程序集（游戏 Assembly-CSharp.dll、Waylith.dll、已索引 Mod DLL 均可）
& $exe hydrate --db catalog.db --overlay local.db --from-dll <Assembly-CSharp.dll>

# 统计 / 列出来源
& $exe stats   --db catalog.db --overlay local.db --out stats.json
& $exe sources --db catalog.db --overlay local.db --out sources.json

# 直接读取完整源码（CLI 等价于 MCP rim_read_source）
& $exe read --db catalog.db --overlay local.db --ref "cs:Waylith!Waylith.Rendering.FrameRenderer" --out source.json
```

## Mod 更新检测与格式检查（本地看板）

`mods` 命令会扫描已收录的本地/工坊 Mod，和数据库里的快照比较，并生成自包含的 HTML 看板：

```powershell
& $exe mods --db .\data\rimworld_base.db --overlay .\data\rimworld_local.db `
  --html .\data\mods.html --out .\data\mods.json
```

直接双击打开 `mods.html` 即可（不需要联网，也不需要额外服务）。看板会显示：

- 已收录 Mod 列表、packageId、版本、当前 ModsConfig 是否启用；
- 相对索引时是否有更新（`已是最新` / `有更新` / `目录缺失`），以及新增、修改、删除的具体文件；
- 格式检查结果（`正常` / `警告` / `无效`）及具体原因。

### 怎么识别有没有更新

- 采集：`build` 会把每个 Mod 在选中 LoadFolder 下的 XML 文件哈希写入基础库；使用 `--include-mod-code` 时，也会把 `Assemblies/*.dll` 和 `Source/**/*.cs` 的哈希写入基础库。
- 比较：`mods` 重新扫描当前磁盘上的 XML/DLL/源码，计算 SHA-256 与数据库快照比较，报告 `added` / `changed` / `deleted`，同时比对 `About.xml` 里的 `name` / `version` / `packageId`。
- 范围：只看本地文件是否与上次索引时不同；**不访问 Steam 或任何网络**，所以它不会告诉你工坊远端是否发布了新版本，只会在文件已经下载/改动到本地后检测到变化。
- 未用 `--include-mod-code` 构建的旧目录只比较 XML，看板会提示 Mod 代码未索引；解决办法是用该开关重新 `build`/`pack`。
- 检测到更新后：XML 变化可用 `update-mod` 增量写入 overlay；DLL/源码或 About 结构变化需要重新 `build`/`pack`。

### 怎么识别格式是否正确

做的是轻量的静态结构检查，不启动游戏：

- `About/About.xml` 是否存在、可解析，`packageId` 与 `name` 是否非空（`packageId` 不含空白；与索引不一致、`name`/`version` 变化会提示）；
- `supportedVersions` 是否包含当前目标版本（例如 `1.7`）——不包含时给出警告；
- `LoadFolders.xml` 是否存在且可解析、根元素是否为 `<loadFolders>`，选中的 LoadFolder 目录是否存在；
- 选中目录下每个 XML 是否可解析、根是否为 `<Defs>` 或 `<Patch>`；`<Patch>` 没有 `<Operation>` 会警告；
- 每个 `Assemblies/*.dll` 是否是合法的托管程序集；
- 纯代码 Mod（没有 XML 但有 DLL/源码）被视为正常并注明；既无 XML 又无可索引代码时警告；
- 有解析错误或非法程序集标记为 `invalid`，只有警告标记为 `warning`，全部通过为 `ok`。

注意：这是“结构/格式”检查，不会判断 Mod 能否在游戏里正常运行、Def 字段类型是否合法、补丁目标是否存在，也不替代游戏日志。

## 仓库结构

```
src/RimcpV3.Probe/         C# .NET 8 控制台：CLI + MCP stdio 服务 + 索引/反编译/图/有效 Def
skills/rimworld-modding/   AI skill：SKILL.md、混合 Waylith 参考、安装说明
examples/                  示例 workspace 配置
tools/waylith-analysis/    Waylith 元数据/调用点分析与直接引擎编译检查工具
RimcpV3.slnx               解决方案
```

## 当前限制

- `rim_effective_def` 只实现静态子集：受支持的 XML Patch 操作与 `ParentName` 继承；自定义 C# PatchOperation、复杂 XPath/条件 Patch 等会明确标记 `unsupported_op`/issue，不会猜测执行；它不是 RimWorld 运行时。
- 反编译源码来自 Mono.Cecil + ICSharpCode.Decompiler；内置输出比 dnSpy 的界面导出更紧凑，语义/方法体保留。旧的 `hydrate --from-dir` 仍可用于 dnSpy 导出的源码树。
- Mod 原始 `.cs` 是文件级全文符号，不做 AST 解析；Mod DLL 只扫描选中目录的 `Assemblies` 顶层，程序集重名时第一份生效。
- 跨程序集图是静态 IL/metadata 证据，不解析虚分派、反射、构造函数和未索引的框架依赖。
- 直接调用 Waylith/宿主内部 API 属于版本敏感用法；以 `SKILL.md` 中的混合规则为准，并在游戏更新后重新生成目录。
- 当前未提供自包含安装器/单文件发布；本机需有 .NET 8。
- 游戏/Mod 更新频繁（如版本变化）时需要重新运行 `pack` 或对增量来源运行 `apply-base`/`hydrate`。
