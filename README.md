# rimcp_v3

RimWorld 1.7+ 的本地知识库与 MCP 工具：索引本机游戏和已启用 Mod 的 C#/XML，让 AI 通过 MCP 查询类型、读取完整源码、搜索 Def/Patch 并查看静态引用关系。另提供一个给人在本机查看的 Mod 状态看板。

本仓库只包含工具自身的源码、skill 和示例；不包含 RimWorld 游戏文件、反编译源码、Mod 文件或数据库。这些内容都在使用者的本机按需读取/生成。

## 声明 / Disclaimer

本工具不是 Ludeon Studios 官方产品，与 Ludeon Studios 没有关联，也未获得其认可。  
`data/`、`docs/` 等本机生成的目录可能包含游戏/Mod 的本地索引或参考内容，仅供个人学习与 Mod 开发使用，请不要上传、分享或再分发其中的游戏文件、反编译内容或其他游戏资源。请支持正版游戏。

> Portions of the materials used to create this content/mod are trademarks and/or copyrighted works of Ludeon Studios Inc. All rights reserved by Ludeon. This content/mod is not official and is not endorsed by Ludeon.

## 环境

- Windows 10/11 x64
- .NET 8 SDK
- 已安装 RimWorld 1.7

## 构建

```powershell
dotnet build .\RimcpV3.slnx -c Release --nologo
```

产物：`src\RimcpV3.Probe\bin\Release\net8.0\RimcpV3.Probe.exe`

## 生成本地知识库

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

首次生成需要几分钟。`--mods-config` 缺省读取当前用户 RimWorld 配置；可用 `--help` 查看全部命令和参数。

## 连接 MCP

```powershell
& $exe mcp `
  --db ".\data\rimworld_base.db" `
  --overlay ".\data\rimworld_local.db" `
  --workspace ".\examples\workspace.current.json"
```

支持 `mcpServers` 的客户端可以这样配置（路径改成你的实际位置）：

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

AI 客户端再加载 [`skills/rimworld-modding/SKILL.md`](skills/rimworld-modding/SKILL.md) 即可使用；安装说明见 [`skills/README.md`](skills/README.md)。

MCP 共 8 个工具：`rim_status`、`rim_sources`、`rim_search`、`rim_read_source`、`rim_effective_def`、`rim_uses`、`rim_used_by`、`rim_inheritors`。

## 本地启动脚本与实时看板

双击仓库根目录的 [`rimcp.cmd`](rimcp.cmd)，会直接启动本机实时看板并打开浏览器。首次运行会提示选择游戏目录、本地 Mod 目录、创意工坊目录和 `ModsConfig.xml`，之后自动保存；需要修改时运行 `rimcp.cmd setup`。

看板页面上提供：

- **重建此 Mod / 来源**：按当前磁盘文件完整重建这一项的 XML、DLL 和源码，写入本地 overlay，不改基础库
- **全量重建**：重建全部来源并预热（耗时较长）
- **删除索引**（仅 Mod）：从本地知识库删除该来源的索引，不删除磁盘上的 Mod 文件；如果 Mod 仍在并启用，下次刷新会以未索引状态重新出现
- **记录当前版本**：把当前状态追加到本地版本历史
- **目录设置**：直接在页面上修改游戏目录、本地 Mod 目录、创意工坊目录和 `ModsConfig.xml`，保存后立即重新扫描，不需要重启
- **DLL 版本页**：查看 `Assembly-CSharp.dll`、`Waylith*.dll`、`Brutal*.dll`、`UnityStubs.dll`、`RimWorld.dll` 等官方 DLL 的版本与 SHA-256 指纹；有 DLL 变化时看板顶部会提示，基线由全量重建/首次运行写入

看板默认从 `5188` 起自动选择可用端口，监听 `127.0.0.1`，自动刷新；预览图直接读取各来源的 `About` 目录，不复制保存。看板不访问 Steam，只查看本机文件变化。

也可以直接用命令行启动：

```powershell
& $exe mods --db ".\data\rimworld_base.db" --overlay ".\data\rimworld_local.db" `
  --serve --open
```

可用 `--game`、`--local-mods`、`--workshop`、`--mods-config` 指定目录。

## 其他常用命令

```powershell
# 仅建立索引
& $exe build --db catalog.db --game <RimWorld目录> --workshop <创意工坊目录> `
  --include-engine --include-mod-code --include-nested --include-cross-graph

# 搜索 / 读取完整源码 / 计算有效 Def
& $exe search --db base.db --overlay local.db --workspace ws.json --query "ThingDef stackLimit"
& $exe read --db base.db --overlay local.db --ref "cs:Assembly-CSharp!Verse.ThingDef" --out source.json
& $exe effective --db base.db --overlay local.db --workspace ws.json --def-type ThingDef --name Door

```

## 示例与限制

- 示例 workspace 和 MCP 配置见 [`examples/`](examples/)。
- `rim_effective_def` 是静态子集，不执行 RimWorld 运行时。
- 源码在首次读取时按需反编译并缓存到本地 overlay；游戏或 Mod 更新后重新运行 `pack`/`build`。
- 当前未提供自包含安装器/单文件发布。
