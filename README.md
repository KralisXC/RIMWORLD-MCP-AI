# rimcp_v3

RimWorld 1.7+ 的本地知识库与 MCP 工具：索引本机游戏和已启用 Mod 的 C#/XML，让 AI 通过 MCP 查询类型、读取完整源码、搜索 Def/Patch 并查看静态引用关系。另提供一个给人在本机查看的 Mod 状态看板。

本仓库只包含工具自身的源码、skill 和示例；不包含 RimWorld 游戏文件、反编译源码、Mod 文件或数据库。这些内容都在使用者的本机按需读取/生成。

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

## 本地菜单与实时看板

双击仓库根目录的 [`rimcp.cmd`](rimcp.cmd)：

- 全量构建（`pack`，重建基础库并预热）
- 增量更新单个 Mod 的 XML（`update-mod`）
- 仅重建基础索引（`build`，不预热）
- 启动实时看板
- 选择并保存游戏目录、本地 Mod 目录、创意工坊目录和 `ModsConfig.xml`

实时看板在本机 `127.0.0.1` 打开（默认从 5188 起自动找可用端口），自动刷新，只读：

```powershell
& $exe mods --db ".\data\rimworld_base.db" --overlay ".\data\rimworld_local.db" `
  --serve --open
```

也可以用 `--game`、`--local-mods`、`--workshop`、`--mods-config` 指定目录。看板会显示已收录的原版、DLC 和 Mod（包括版本、启用状态、更新/格式状态与 About 预览图）；预览图直接读取目录，不复制保存。实时页不会更新 Mod 或索引；版本历史只在手动运行 `mods` 或点击“记录当前版本”时写入本地 `mods-history.json`。看板不访问 Steam，只查看本机文件变化。

## 其他常用命令

```powershell
# 仅建立索引
& $exe build --db catalog.db --game <RimWorld目录> --workshop <创意工坊目录> `
  --include-engine --include-mod-code --include-nested --include-cross-graph

# 搜索 / 读取完整源码 / 计算有效 Def
& $exe search --db base.db --overlay local.db --workspace ws.json --query "ThingDef stackLimit"
& $exe read --db base.db --overlay local.db --ref "cs:Assembly-CSharp!Verse.ThingDef" --out source.json
& $exe effective --db base.db --overlay local.db --workspace ws.json --def-type ThingDef --name Door

# 增量更新 Mod XML（写入 overlay）
& $exe update-mod --db base.db --overlay local.db --workspace ws.json --package-id <id> --game <RimWorld目录>
```

## 示例与限制

- 示例 workspace 和 MCP 配置见 [`examples/`](examples/)。
- `rim_effective_def` 是静态子集，不执行 RimWorld 运行时。
- 源码在首次读取时按需反编译并缓存到本地 overlay；游戏或 Mod 更新后重新运行 `pack`/`build`。
- 当前未提供自包含安装器/单文件发布。
