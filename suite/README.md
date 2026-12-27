# Placemaker 游戏内套件（2026-12-27 整城设计器版）

套件启动真实游戏、执行场景步骤、按步骤截图并收集 `Placemaker.log` / `Player.log`；每个场景与整次运行会写入
自动判定 `verdict`（`summary.json` / `summary.md`：步骤或截图报错、Placemaker 错误/异常日志、场景状态异常即 FAIL，
`Run-Suite.ps1` 在 FAIL 时退出码 1），人（或 Agent）仍应读日志与图片确认画面。旧的区域工具场景已随 `original` 分支归档；
当前场景都在 `suite/scenarios/`：

| 场景集 | 内容 |
| --- | --- |
| `city.json` | 新档暂停 → 选择/切换模板、修改商业/工业/公园、另存自定义模板、删除模板 → 预览（整城骨架与数量）→ 依次建造 → 截图/地形图 → 真实 45 s 模拟生长与设施统计；第二个场景验证建造中途取消并恢复速度 |
| `city-plazas-tunnels.json` | Plains 地图上深圳模板、公园升到优质：预览检查广场分项（小型/商务广场）、既有公路/铁路下穿与跳过统计、规划校验行与无告警；再整城建造并核对广场实体与 0 失败 |
| `city-templates.json` | 7 个内置模板逐一规划整张地图（不建造），检查每个模板的水、排污、电力与服务告警 |
| `city-cancel-plan.json` | 预览规划进行中取消，回到设计步骤并恢复原速度 |

## 本机（Gane 的 Windows）运行

```powershell
set PATH=D:\DevTools\dotnet-sdk;%PATH%
set AutomaticallyUseReferenceAssemblyPackages=false
set TargetFrameworkRootPath=C:/Users/Gane/.nuget/packages/microsoft.netframework.referenceassemblies.net48/1.0.3/build/
powershell -File tools\suite\Run-Suite.ps1 -Set suite\scenarios\city.json -Direct `
  -ResultsRoot D:\GitHub\placemaker\.forensics\suite\runs -Opt "world=map:Plains"
```

- `-Direct` 绕过队列直接跑本机游戏；结果在 `ResultsRoot` 新建的 `YYYYMMDD-HHMMSS-city/` 目录：
  `scenarios/*.json`（每步耗时、错误、状态快照、`ui` 点击路径）、`shots/*.png`、`logs/Placemaker.log`、`summary.md`。
- 需要 Steam 已启动（Cities: Skylines II 1.7.0f1 在 F 盘）。新游戏用 `-Opt "world=map:Plains"` 指定地图。
- 场景中的 `{"do":"city","action":"..."}` 步骤由 `Game/Suite/SuiteSteps.City.cs` 驱动真实面板按钮（有
  `data-testid` 时点击，否则触发 `Placemaker.<trigger>` / 直接调用 `ICityService`），步骤记录里的 `ui.path`
  说明走了哪条路径；`grow` / `facts` 使用套件现成的城市模拟与设施统计。
- 开发迭代常用：`dotnet test Tests/Placemaker.Tests/Placemaker.Tests.csproj -c Release`（59 项）；
  完整构建 `dotnet build Placemaker.csproj -c Release -p:Deploy=false`（含 UI `webpack` 打包）。
