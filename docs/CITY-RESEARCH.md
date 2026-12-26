# 整图建城 V0 引擎摸底（2026-12-21）

V0 的问题与验收见 `docs/CITY.md`。这份文档记录每个问题的答案、依据（反编译源码 + 游戏内实测）
和对后续版本的影响。

## 0. 环境与证据

- 本机游戏：Cities: Skylines II **1.7.0f1 (1452.d68f)**，Steam 版装在
  `F:\SteamDownloads\steamapps\common\Cities Skylines II`。仓库 `AGENTS.md` 写的是 1.6.2f1，注意版本差。
- 反编译：`ilspycmd 11.3.0`（装在 `D:\DevTools\ilspy`）反编译本机 `Game.dll` 到
  `C:\Users\Gane\AppData\Local\Temp\pm-decomp\game`（4 759 个文件）。下文源码路径都相对这个目录。
- 游戏内证据（本机游戏运行器，`-Direct` 模式，结果在 `D:\GitHub\placemaker\.forensics\suite\runs\`）：
  - `show-roads-default-1221-214242-39ed`：600×600 m 地块，roads 默认类型（道路基线）。
  - `20261221-215125-v0-probe-set`：沙盒运行时开关、地图块与外部连接、预制体清单。
  - `20261221-215349-v0-probe2-set`：服务建筑 / 公用设施经定义通道放置。
  - `20261221-215927-v0-probe3-set`：600×600 m 整块分区（一个 marquee 覆盖全区）。
  - `show-stripMall-default-1221-215528-4755`：600×600 m 地块跑商店类型（结果见第 6 节）。
- 探针是临时的套件步骤（`Game/Suite/SuiteProbeV0.cs` + `probe` 步骤），只为 V0 取证据，研究完成后已撤回。

### 运行环境备注（换一台机器时照做）

- 本机原本没有 .NET SDK；已装 .NET 9/10 SDK 到 `D:\DevTools\dotnet-sdk`，`ilspycmd` 到 `D:\DevTools\ilspy`。
- 编译（游戏引用路径用 `-p:ManagedPath` 指到本机 `Managed`）：

  ```
  set PATH=D:\DevTools\dotnet-sdk;%PATH%
  set AutomaticallyUseReferenceAssemblyPackages=false
  set TargetFrameworkRootPath=C:/Users/Gane/.nuget/packages/microsoft.netframework.referenceassemblies.net48/1.0.3/build/
  dotnet build Placemaker.csproj -c Release -p:Deploy=false -p:ManagedPath="F:\...\Cities Skylines II\Cities2_Data\Managed"
  ```

- 套件脚本写死的是 lead 的目录（`C:\Program Files (x86)\Steam\...`、`C:\Users\jack\...`）。本机做法：
  - 给游戏目录建目录联接：`mklink /J "C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II" "F:\SteamDownloads\steamapps\common\Cities Skylines II"`；
  - 用 `-Direct -ResultsRoot D:\GitHub\placemaker\.forensics\suite\runs`，单机够用；
  - 工作区里还有三处未提交的套件小改（`Show.ps1` 把 `-ResultsRoot` 传给 `Run-Suite`；
    `GameQueue.ps1` / `ModsInstall.ps1` 允许用 `PLACEMAKER_GAME_QUEUE_RUNS` 指定结果目录，不再要求
    `PLACEMAKER_GAME_QUEUE` 同时存在）。走队列还需要这些改动先提交，因为队列只跑已提交的脚本。
- 启动游戏前 **Steam 必须正在运行**，否则 Cities2 启动约 30 秒后以 `SteamAPI.Init() failed` 退出。
- `npm ci` 已在 `UI/` 装好；第一次构建 UI 会自动跑 `npm run build`。

## 1. 答案总表

| 问题       | 答案                                                                                                                                                        | 依据              |
| ---------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------- |
| 运行时沙盒 | 新游戏沿用三个 override；已有城市也能在运行时切换：解锁全部 + 无限资金 + 全部地图块                                                                         | 源码 + 探针实测   |
| 服务建筑   | 用 `CreationDefinition` + `ObjectDefinition` 放在路边即可，游戏按普通建筑初始化并给服务组件                                                                 | 源码 + 探针实测   |
| 水电污水   | **普通道路自带水管、污水管和低压电**；高速公路和桥梁只有低压电、没有水/污水。只需把泵站/排污口/电厂/变电站接到路网（必要时加高压线/管道）                   | 预制体清单 + 源码 |
| 分区       | 沿路 `Zoning` marquee 定义走原版 `GenerateZonesSystem`；8 m 网格，离路最多 6 格（48 m）；600 m 地块 3 520 格 0.36 秒                                        | 源码 + 探针实测   |
| 地图数据   | 14 336 m 见方（205.5 km²），23×23 = 529 个 623.3043 m 地图块；锁定块带 `Native`；初始 9 块；外部连接 12 个对象 + 84 条网络边                                | 源码 + 探针实测   |
| 基线       | 600 m 地块道路：规划 157–225 ms、建设 342 ms / 18 帧、最差帧 83.5 ms；分区 1 个 marquee 3 520 格 0.36 s（最差帧 22.5 ms）；商店类型在该尺寸规划 12 s 后报错 | 游戏内实测        |

## 2. 沙盒（全解锁 + 无限资金 + 全部地图块）

### 源码

- `Game.City\CityConfigurationSystem.cs`：三个开关都有「新游戏 override」与「存档读入」两套：
  `overrideUnlockAll/overrideUnlimitedMoney/overrideUnlockMapTiles` → `OnGamePreload` 复制到
  `unlockAll/unlimitedMoney/unlockMapTiles`；`Deserialize` 读入 `m_LoadedUnlockAll` 等并（未 override 时）覆盖。
  `OnGameLoaded` 只做一件事：`m_UnlockAllSystem.Enabled = unlockAll;`（一次性，不在每帧重复）。
  `Serialize` 写的是 `m_UnlimitedMoney`、`m_UnlockAll`、`m_UnlockMapTiles`，所以运行时把属性设上后存档会保留。
- `Game.Prefabs\UnlockAllSystem.cs`：`OnUpdate` 一次性执行 `UnlockAllImpl` 然后 `Enabled = false`：给所有
  `Locked`（排除 `MilestoneData`）的预制体发 `Unlock` 事件，然后 `MilestoneSystem.UnlockAllMilestones()`、
  `UIHighlightSystem.SkipUpdate()`、`SignatureBuildingUISystem.SkipUpdate()`。
- `Game.Prefabs\UnlockSystem.cs`：处理 `Unlock` 事件，`SetComponentEnabled<Locked>(prefab, false)`
  （`Locked` 是可启用组件，解锁 = 把 Locked 关掉）。
- `Game.Simulation\CitySystem.cs`：只在 `PostDeserialize` 且 `Purpose.NewGame/LoadGame` 时把
  `PlayerMoney.m_Unlimited = m_CityConfigurationSystem.unlimitedMoney`；运行时切换要直接改城市实体上的 `PlayerMoney`。
- `Game.City\PlayerMoney.cs`：`m_Unlimited` 为真时 `money` getter 直接返回 `kMaxMoney`（2 000 000 000），
  `Add/Subtract` 只改隐藏的 `m_Money`。所以所有 `money.money >= cost` 判断（包括
  `Game/Build/BuildService.Cost.cs` 的 `CanAffordNets`）在无限资金下都会通过。
- `Game.Simulation\MapTilePurchaseSystem.cs`：`UnlockMapTiles()` 对所有 `MapTile + Native + Area` 调用
  `UnlockTile`（移除 `Native`）；`m_OwnedTileQuery = MapTile 且无 Native`。`CityConfigurationSystem.unlockMapTiles`
  为真时 `GetMapTileUpkeepEnabled()` 返回 false；`Game.Tutorials\TutorialSystem.cs` 在初始化教程锁时调用
  `UnlockMapTiles()`（新游戏全解锁就是从这里来的）。

### 运行时切换配方（已有城市）

```
cityConfigurationSystem.unlockAll = true;
unlockAllSystem.Enabled = true;                    // 它下一次 OnUpdate 解锁全部并发里程碑解锁事件

cityConfigurationSystem.unlimitedMoney = true;
var pm = EntityManager.GetComponentData<PlayerMoney>(citySystem.City);
pm.m_Unlimited = true;
EntityManager.SetComponentData(citySystem.City, pm);

cityConfigurationSystem.unlockMapTiles = true;
mapTilePurchaseSystem.UnlockMapTiles();
```

### 游戏内实测（`20261221-215125-v0-probe-set`）

- 新沙盒开局状态：`cfg[unlockAll=True unlimitedMoney=True unlockMapTiles=True]`、`lockedPrefabs=0`、
  `tiles[owned=529 native=0 start=9]`、`money[unlimited=True money=2000000000]`、`unlockAllSystem.Enabled=False`。
- 无限资金运行时切换：把 `PlayerMoney.m_Unlimited` 设回 false → `money=6191944`（真实金钱）；
  再用上面的配方 → `money=2000000000 unlimited=True`。
- 地图块运行时解锁：给一个已拥有地图块加回 `Native` → `lockedTiles=1`；`cfg.unlockMapTiles=true` +
  `MapTilePurchaseSystem.UnlockMapTiles()` → `lockedTiles=0`。
- 全解锁运行时切换：给已解锁预制体 `PoliceStation01` 重新启用 `Locked` → `lockedPrefabs=1`；
  `cfg.unlockAll=true` + `UnlockAllSystem.Enabled=true` → 10 帧后 `lockedPrefabs=0`、该预制体 `locked=False`、
  系统自己回到 `Enabled=False`。

### 对后续的影响

- V1 两种入口都能做：新游戏用三个 override（最干净）；已有存档在运行时切换也已经实测可用。
  切换后建议在日志里记录改了什么；是否禁用成就等副作用留给 V1 实测。

## 3. 服务建筑（功能性建筑）

### 源码

- 建筑实体由定义通道生成：`Game.Tools.CreationDefinition`（`m_Prefab`）+ `Game.Tools.ObjectDefinition`
  （位置 / 旋转等），`Apply` 时随预制体原型生成实体（和游戏自带放置工具走同一条路）。
- `Game.Buildings\InitializeSystem.cs`：对 `Updated` 的新建筑，按预制体上的能力组件补运行时组件——
  `ElectricityConsumer`（`BuildingData`/`ElectricityConsumerData`）、`WaterConsumer`、
  `GarbageProducer`、`MailProducer`，并由 `CoverageElement/CoverageData` 加 `CoverageServiceType`
  共享组件；同时把建筑的道路边入队给水/电/垃圾等连接图系统重算。
- `Game.Buildings\RoadConnectionSystem.cs`：为建筑找最近的道路边写入 `Building.m_RoadEdge`
  （`RoadConnectionUpdated` 事件），`BuildingFlags.RequireRoad` 的建筑需要它。
- 服务预制体上的 `Game.Prefabs\CityServiceBuilding.cs` 给建筑原型加 `CityServiceUpkeep`、`Resources`、
  `TripNeeded`、`GuestVehicle`、`OwnedVehicle`；各服务自己的数据类（`FireStationData`、`HospitalData`、
  `PoliceStationData`、`GarbageFacilityData`、`SchoolData`、`DeathcareFacilityData`、`ParkData` 等）
  带容量/覆盖数据，`CoverageData`（`m_Service/m_Range/m_Capacity/m_Magnitude`）提供覆盖范围与容量。

### 预制体清单（游戏内探针 `probe prefabs`，主建筑，不含扩展件）

| 类别 | 可用的主建筑（地块 = 4 m 格）                                                                                                                                                                 | 覆盖 / 容量数据                                                                                    |
| ---- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------- |
| 消防 | FireHouse02 3×4（最小）、FireHouse01 5×5、FireStation01 14×18                                                                                                                                 | FireRescue r=5000 cap=25000（FireStation01 r=10000 cap=100000）                                    |
| 医疗 | MedicalClinic02 5×5、MedicalClinic01 11×6、Hospital01 23×10                                                                                                                                   | Healthcare r=2500 cap=7500 / r=5000 cap=15000 / r=7500 cap=50000                                   |
| 警察 | PoliceStation02 5×5、PoliceStation03 6×6、PoliceStation01 12×7、PoliceHeadquarters01 18×20                                                                                                    | Police r=5000 cap=20000~25000 / r=10000 cap=100000                                                 |
| 教育 | ElementarySchool02 9×6、ElementarySchool03 6×8、HighSchool02 12×8、College01 22×16、University01 40×28                                                                                        | Education r=1500 cap=7500 / r=3500 cap=15000（中小学带覆盖）                                       |
| 垃圾 | Landfill01 17×15、RecyclingCenter01 22×18、IncinerationPlant01 25×27                                                                                                                          | 无 `CoverageData`（按设施容量/车辆处理）                                                           |
| 殡葬 | Crematorium01 8×10、Cemetery02 14×6、Cemetery01 16×25                                                                                                                                         | 无 `CoverageData` 打印                                                                             |
| 公园 | BasketballCourt01 3×4、BicyclePark01 4×4、BotanicalGarden01 12×16 等                                                                                                                          | Park r=2500~10000 cap=1000~9000                                                                    |
| 供水 | WaterPumpingStation01 4×6、DesalinationPlant01 11×21、GroundwaterPumpingStation01 6×6、WaterTower01/02/03 4×4/2×2/1×1                                                                         | 100000 SurfaceWater / 1000000 SurfaceWater / 75000 Groundwater / 30000、15000、10000（types=None） |
| 污水 | SewageOutlet01 2×2、WastewaterTreatmentPlant01 12×10                                                                                                                                          | SewageOutletData；处理厂另带 WaterPumpingStationData cap=0                                         |
| 发电 | SmallCoalPowerPlant01 14×16（最小）、CoalPowerPlant01 50×40、GasPowerPlant01 27×38、NuclearPowerPlant01 72×41、WindTurbine01~03 3×3/2×2/2×2、Solar 36×69、Geothermal 44×35、Hydroelectric 6×9 | PowerPlantData：200000 / 3000000 / 2500000 / 7500000 / 其余 prod=0（依赖环境）                     |
| 变电 | TransformerStation02 3×4、TransformerStation01 6×7                                                                                                                                            | TransformerData                                                                                    |

- 清单里还有大量扩展件（名字带 `Extension Wing`、`Garage`、`Storage Extension` 等），它们同样有
  `BuildingData`，规划时**必须过滤掉**（按预制体类型是否为 `BuildingExtensionPrefab`，或看有没有扩展/升级
  需求；V4/V5 落地时再定具体判据）。
- 预制体统计：`indexed=44694`，`service=62`（服务建筑 + 公园 + 扩展件，探针只打印了公园 8 个且全部服务类），
  `utilityBuildings=23`，`utilityNets=96`。

### 游戏内实测（`20261221-215349-v0-probe2-set`）

- 在固定夹具的 Survive 街区南侧路边，经 `ObjectDefinition` 放 `FireHouse02`（3×4）：
  45 帧后建筑存在，`Building.m_RoadEdge=ok`，组件 `[WaterConsumer, ElectricityConsumer, GarbageProducer, FireStation]`。
  说明游戏把它当正常服务建筑初始化（服务组件 + 覆盖 + 接路）。
- 同一轮放 `SmallCoalPowerPlant01`（14×16）：`roadEdge=ok`，组件
  `[WaterConsumer, GarbageProducer, ElectricityProducer]`。
  `TransformerStation02`（3×4）也放置成功（`roadEdge=ok`；探针检查列表里没含变压器组件）。
- 代价：14×16 建筑那一步最差帧 145.3 ms（放置那一帧的世界更新），V6 的按帧预算需要把它考虑进去。

### 对后续的影响

- V5 服务建筑直接用定义通道放，不需要新的“建筑生成”机制；要做的是：挑主建筑、选点位（沿路、地块够大）、
  过滤扩展件、统计覆盖与容量、验证工人到岗与覆盖生效（放到 `grow` 里看）。
- 服务设施的地块明显比普通房屋大（垃圾场 17×15 格 = 68×60 m，大学 40×28 格），街区划分时要预留。

## 4. 水、电、污水

### 关键发现：普通道路本身就是水管、污水管和低压电线

游戏内 `probe prefabs`（`20261221-215125-v0-probe-set`）显示道路预制体自带：

- `WaterPipeConnectionData`：fresh=1 073 741 823、sewage=1 073 741 823、storm=0（最大值，等于无限容量）；
- `ElectricityConnectionData`：`Low` 电压、cap=400 000、双向。

例外（重要）：

- **高速公路**（Highway Oneway/Twoway 各车道）与 **各类桥梁**（Truss Arch、Suspension、Cable-stayed、
  Wooden Covered Bridge 等）只有低压电 `elec[Low cap=400000]`，**没有 `water[...]`**（不携带水管/污水管）；
- 普通道路（Small/Medium/Large Road 及各种变体、Alley、Gravel Road、Pedestrian Street、
  Pedestrian Street Small、Quay 码头道路）全部带水 + 污水 + 低压电；
- 轨道（Train/Tram/Subway）只有低压电 40 万或 10 万；不相关。

管网 / 电线预制体（独立可建的 net）：

| 名称                                      | 类型 / 层              | 宽度       | 容量                            |
| ----------------------------------------- | ---------------------- | ---------- | ------------------------------- |
| Small Water Pipe / Large Water Pipe       | WaterPipe              | 2 m / 3 m  | fresh 1 073 741 823             |
| Small Sewage Pipe / Large Sewage Pipe     | SewagePipe             | 2 m / 4 m  | sewage 1 073 741 823            |
| Combined Small Pipe / Combined Large Pipe | WaterPipe + SewagePipe | 4 m / 7 m  | fresh + sewage 各 1 073 741 823 |
| Low-voltage Line / Ground Cable           | PowerlineLow           | 4 m / 2 m  | 800 000 / 800 000               |
| High-voltage Line / Ground Cable          | PowerlineHigh          | 30 m / 8 m | 4 000 000                       |

（另有各自的 Marker 预制体，不用于规划。）

### 连接与容量机制（源码）

- `Game.Simulation\WaterPipeEdgeGraphSystem.cs`：所有带 `Game.Net.WaterPipeConnection` 组件的边
  （道路和管道都有）接入水流图，容量取自预制体 `WaterPipeConnectionData`；
  `ElectricityEdgeGraphSystem.cs` 对带 `Game.Net.ElectricityConnection` 的边做同样的事
  （容量/方向取自 `ElectricityConnectionData`）。
- `WaterPipeRoadConnectionGraphSystem.cs` / `ElectricityRoadConnectionGraphSystem.cs`：建筑的
  `Building.m_RoadEdge`（道路边）上若挂着需要水电的 `ConnectedBuilding`，就把该道路边接入管网/电网。
- `WaterPipeBuildingGraphSystem.cs` / `ElectricityBuildingGraphSystem.cs`：泵站、污水厂等设施通过自身
  子网（`SubNet`，带 `WaterPipeValveConnection` 的标记节点）接入管网；消费者 / 生产者的节点由
  `WaterConsumer`、`WaterPumpingStation`、`SewageOutlet` 等组件驱动。
- `Game.Buildings\InitializeSystem.cs` 给新建筑挂 `WaterConsumer` / `ElectricityConsumer` 等组件，
  并把道路边入队重算。
- 状态字段（V4 验证用）：`WaterConsumer` 有 `waterConnected`、`sewageConnected`、`m_WantedConsumption`、
  `m_FulfilledFresh`、`m_FulfilledSewage`；`ElectricityConsumer` 有 `electricityConnected`、
  `m_WantedConsumption`、`m_FulfilledConsumption`。

### 游戏内实测

- `20261221-215349-v0-probe2-set`：`SmallCoalPowerPlant01` 与 `TransformerStation02` 经定义通道放在
  路边成功，`roadEdge=ok`；电厂有 `ElectricityProducer`。
- 完整通水通电（要水体和负荷）没有在 V0 验证：套件夹具在启动时会清空所有水体
  （`water reset (no water left on the map)`），供水泵站/排污口需要水面或地下水。
  V4 做功能验证时要保留/造一个水体（`Game/Suite/SuiteFixture.Water.cs` 已有水体相关夹具代码可复用）。

### 对后续的影响

- V4 比原设想简单：**不需要沿每条路再铺管道/电线**——普通道路已经是水、污水、低压电的载体。
  V4 的核心变成：按人口/岗位估算容量 → 选地址放泵站、排污口、电厂（必要时变电站 + 高压线）→ 接到路网上；
  并处理“高速公路 / 桥梁不带水”的情况（跨水用桥时在两端或另铺水/污管）。
- 选址规则要遵守：泵站（`SurfaceWater`）要靠水面、地下水站靠地下水；`WaterTower` 是储水/调峰（types=None）。
- 低压电网单路容量 400 000，电厂最小（SmallCoal）200 000；大电厂要高压线（4 000 000）到变电站降压。

## 5. 分区

### 源码

- `Game.Tools\Zoning.cs`：`Zoning { Quad3 m_Position; ZoningFlags m_Flags }`。
- `Game.Tools\GenerateZonesSystem.cs`：查询 `CreationDefinition + Zoning + Updated`，`FillBlocksListJob`
  匹配已有 `Game.Zones.Block`（道路旁的 zone block，`Game.Zones\SearchSystem` 空间树），
  `CreateBlocksJob` 生成/更新 `Game.Zones.Cell`；`ApplyZonesSystem.cs` 应用带 `Temp` 的 Block。
- `Game.Zones\ZoneUtils.cs`：`CELL_SIZE = 8f`，`MAX_ZONE_DEPTH = 6`（离路最多 6 格 = 48 m）。
- 仓库现有路径：`Core/Layers/Common/ZoneKinds.cs`（11 种分区预制体 id）、
  `Core/Layers/AddOns/EdgeZoningAddOn.cs`（沿街 frontage 分区）、
  `Core/Build/ZoneGuard.cs`、`ZoneBlockPredictor.cs`（按规划道路预测/对齐 zone block、保护城市街道）、
  `Game/Build/BuildService.PreZone.cs`、`BuildService.ZoneBlock.cs`（发射 `Zoning` marquee 并审计）。
- 没查到全局数量上限；规模成本主要在 `Cell` 实体数量与每帧的 Cell/Block 系统。
  分区只对已有道路产生的 zone block 生效（`ZoneBlockPredictor` 正是为此）。

### 游戏内实测

- 600×600 m 地块（36 街区、8 329 m 道路，`20261221-215927-v0-probe3-set`）：
  对整块地发射 **1 个** `Zoning` marquee（`EU Residential Low`，`Zone | Marquee | Overwrite`），
  已分区格数 248 → 3 768（+3 520 格），fixture 工具往返（含清空/应用/等 30 帧）**0.36 秒**，
  该步骤最差帧 **22.5 ms**。
- 对照：`Show.ps1 -Category shops -Type stripMall -Size 600x600`
  （`show-stripMall-default-1221-215528-4755`）：规划 12 000 ms 后 `build disabled: Placemaker.Reason.PlanErrors`，
  没有建成。说明**现有商店类配方不适合直接铺在 600 m 大块上**，城市模式必须按街区（小地块）调用配方。

### 对后续的影响

- 分区发射路径成熟：每个区块一个 marquee 即可；3 520 格 / 36 ha 对应整图（205.5 km² ≈ 571 个 600 m 地块）
  满铺约 200 万格——注意 `Cell` 实体规模，V2/V3 规划时只对真正要开发的街区分区，
  并在 V2/V6 实测整图分区/建造的耗时与实体数。
- 城市级“街区配方”不能用现有大区域类型的默认调用方式：要按单个街区（通常远小于 6 ha）的尺寸生成。

## 6. 地图数据与基线

### 地图（源码 + `20261221-215125-v0-probe-set`）

- 大小：**14 336 m × 14 336 m**（205.5 km²），= 23 × 23 = **529 个地图块**，每块 623.3043 m
  （`Game.Areas\MapTileSystem.cs`：`LEGACY_GRID_WIDTH/LENGTH=23`、`LEGACY_CELL_SIZE=623.3043f`，
  实体含 `MapTile + Area + 4×Node` 四角；真实地图用同一套尺寸）。
- 边界：探针实测所有 `MapTile` 的 `Node` 范围 `(-7168,-7168)..(7168,7168)`。
- 初始只有中心 3×3 = **9 块**（`MapTileSystem.m_StartTiles`）；锁定块带 `Game.Common.Native`。
  沙盒新游戏 529 块全部拥有，`native=0`。
- 站点采样（仓库 `Game/Preview/SiteCapture.cs` 已有）：
  `TerrainSystem.GetHeightData()` + `TerrainUtils.SampleHeight`（夹具日志：地形 scale 4096 m，
  playable 14 336 m at (-7168,-7168)）；
  `WaterSystem.GetSurfacesData()` + `WaterUtils.SampleDepth`（8 m 网格水深刻度）；
  附近路网/障碍/zone block 的空间查询也在 `SiteCapture` 里。
- 外部连接（探针实测）：
  - 对象 12 个（`Game.Objects.OutsideConnection`）：Road 单向 ×4（东边界 (-999/-979, x≈7169) 两条、
    西边界 (-2811/-2831, x≈-7172) 两条）、Train 双向 ×1（7172,-906）、Ship 双向 ×2
    （(7271,-6682) 与 (-7271,-6466)）、Air ×4（(-7166,-626)、(7166,-2151)、(-7161,3263)、(-1794,-7166)）、
    Powerline ×1（(-7181,-1614)，预制体名 `Powerline Outside Connection`，没有 `OutsideConnectionData`）。
  - 网络边 84 条（`Game.Net.OutsideConnection`）：全部是 `Connection Lane`。
  - 类型取自预制体 `OutsideConnectionData.m_Type`（`Game.Objects\OutsideConnectionInitializeSystem.cs`）。
- 规划对外接驳：从 `OutsideConnectionData` 为 Road 的对象/`Connection Lane` 找到高速端点，
  至少要接到东、西两组单向高速口。

### 基线实测

| 项目                                      | 结果                                                                                                                                                                    | 来源                                      |
| ----------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------- |
| 600×600 m 平地块（36 ha）`roads` 默认类型 | 规划 157–225 ms；8 329.1 m 道路、36 街区、65 路口、138 条边；建设 342 ms / 18 帧；最差帧 83.5 ms（选区域步骤最差帧 152.8 ms）；审计 planned 138 = built 138，left out 0 | `show-roads-default-1221-214242-39ed`     |
| 同一地块 1 个 marquee 全分区              | 3 520 格，fixture 往返 0.36 s，步骤最差帧 22.5 ms                                                                                                                       | `20261221-215927-v0-probe3-set`           |
| 同一地块 `stripMall`（商店类型）          | 规划 12 s → PlanErrors，未建成                                                                                                                                          | `show-stripMall-default-1221-215528-4755` |
| 放置一栋 14×16 格建筑                     | 步骤 0.85 s，最差帧 145.3 ms                                                                                                                                            | `20261221-215349-v0-probe2-set`           |
| 每张相机截图（45°/俯视）                  | 1.4–1.6 s，最差帧 27–99 ms                                                                                                                                              | 上述 Show 运行                            |

外推（只作量级参考）：按 600 m 地块道路密度 × 571 块 ≈ 整图 4 750 km 道路 / 约 7.9 万条边；
建设时间若线性 ≈ 342 ms × 571 ≈ 3.3 分钟（真实规划会稀疏些，且要算上服务、水电与暂停状态）。

## 7. 对规划的影响（决定与遗留）

已在 `docs/CITY.md` 第 5 节更新：

- 沙盒：运行时切换路径已实测，不必只靠“新建沙盒城市”；新游戏仍用三个 override。
- 市政：普通道路自带水/污/低压电，V4 不必“沿路铺满管道”，重点是设施选址、容量和高速/桥梁例外。
- 服务建筑：定义通道可直接放；过滤扩展件；地块尺寸差异大，街区规划要留大块地。
- 地图单位：地图块（529 块，623 m）；`docs/CITY.md` 里的 159 km² / 441 块 / 600 m 数字已按实测改正。
- 基线：36 ha 级道路 0.34 s 建成但有 83–153 ms 毛刺；分区 0.36 s；大建筑放置 145 ms 毛刺——
  V1 的进度/暂停框架和 V6 的按帧预算以此为准。

遗留到后续版本验证/确定的点：

1. 运行时沙盒切换的副作用（成就、教程提示、里程碑奖励事件）——V1 实跑确认。
2. 服务建筑工人/覆盖真正生效（放到 `grow` 里看覆盖率与工人）——V5。
3. 水电容量与高压/变压器的完整链路（带水体、带负荷）——V4。
4. 主建筑 vs 扩展件的过滤判据（`BuildingExtensionPrefab` / `ServiceUpgrade`）——V4/V5 定。
5. 整图分区与建设时的实体数/内存/耗时——V2、V3、V6 实测。

## 8. V9 下穿隧道（道路隧道组成与高程，游戏内实测）

V9 的「普通道路从高速下方穿过」依赖游戏对道路 `CompositionFlags` 的判定与 `Upgraded` 覆盖；实验跑道
（平坦地块上的 `Small Road`：地面 → 坡道 → 深段 → 坡道 → 地面，随后让高速路从上方横穿）确认了以下事实：

- **没有独立的隧道道路预制体**：64 个 `RoadData` 道路预制体的 `PlaceableNetData.m_UndergroundPrefab` 全是
  `null`，`NetGeometryData.m_Flags` 也没有 `LoweredIsTunnel`；道路隧道是同一预制体 + 隧道组成（composition）
  网格。所有道路的 `m_ElevationLimit = 4 m`、`m_MaxSlopeSteepness = 0.20`（Alley / Gravel 为 0.30）。
- **自然判定**：`CompositionSelectSystem` 用 `NetCompositionHelpers.GetElevationFlags` 从边中点与两端节点
  的 `Elevation`（相对地形）判组成。没有 `LoweredIsTunnel` 时，`General.Tunnel` 要求两端都 ≤ -2L（-8 m）
  且中点有一侧 ≤ -3L（-12 m）；否则只要某处 ≤ -L（-4 m）就是 `Lowered`。`CourseSplitSystem` 会按
  `GetElevationType` 的 ±2 / ±4 / ±12 m 阈值自动切边；实测 9.3% 坡道从地面下到 -16 m 时，游戏在约 -3.3 m、
  -7.5 m、-13.9 m 处切边，深段得到 `General.Tunnel`。
- **强制隧道组成**：在发射定义上附 `Upgraded { m_Flags = CompositionFlags.General.Tunnel }`（`PlannedNet.Tunnel`
  经 `Upgrades = ["Tunnel"]` 写入）后，坡道与深段无论高程都选到含 Tunnel 的组成（坡道同时带 `Side.Lowered`
  标志，形成 Tunnel+Lowered 的动态组成），地面段仍是普通道路；在两种组成的交界节点上，游戏自动生成
  `HighTransition` / `LowTransition` 隧道洞门（草皮土坡 + 混凝土门脸）并让坡道从洞门入地。实测在地面高程
  强制 Tunnel 会让道路表面「消失」（只剩洞口），所以只有坡道与深段强制 Tunnel，地面段保持普通组成。
- **组成净空**：实测 `NetCompositionData.m_HeightRange`：普通道路 -1.8..+5.0 m，隧道组成 -2.0..+6.0 m。
  高速在 0 m（路面）下方穿过时，隧道中线至少要在 7.8 m 深；深 10 m 时高速横穿无任何验证错误、保持原样；
  若高速压在 `Lowered` 坡道上（非 Tunnel），游戏会把高速自动抬成 +8 m 的桥（`Elevated`），不符合
  「高速保持原样」。因此 V9 的 `TunnelCover = 8.5 m`（最小 1.2 m 净空），且整条高速走廊必须落在
  Tunnel 组成的深段下。
- **高程采样必须写入 `CoursePos.m_Elevation`**：`CourseSplitSystem.CourseHeightData` 用两端
  `CoursePos.m_Elevation` 求 `bounds.max`；若为 0，则曲线内部高度从地形重算，坡道会先贴地再在末端以最大
  坡度猛降（还有 2 m 级「net sag」）。`BuildService.Emit` 的 `Depress` 把两端设为 `min(0, 计划 y - 地形)` 后，
  采样曲线严格按设计线性下降，`net sag` 消失。
- **管线**：隧道组成边仍带 `WaterPipeConnection` / `ElectricityConnection`（来自道路预制体），实测 105/105
  个隧道段都有供水、污水和低压电；泥水/污水管网随道路连续穿过下穿段。
- **坡度/洞口**：强制 Tunnel 后洞口在地面节点（坡道起点），洞门结构与平面过渡由组成的
  `HighTransition` / `LowTransition` 生成；`TunnelMaxGrade = 0.19`（游戏上限 0.20，留采样余量）、
  `TunnelJunctionLead = 6 m` 让洞门不压到路口。`CompositionSelectSystem` 的竖向高程只影响组成选择，
  故深段需求由 `TunnelCover` 与坡度常量共同决定。
- **高速横穿的路线约束**：因为坡道+深段需要约 150–170 m 的纵向长度（185 m 网格的 ±10~15 m 中心窗口内
  才放得下），V9 在规划阶段用 16 m 细网格 A* 让高速中心线只在每个网格边的「可行穿越窗口」内穿越
  （窗口按 `CityUnderpass.TryBuild` 对当地地形逐 2 m 扫描），同时避开网格节点半径 `half + offset + 6 m`
  （±10 m 双幅车道的两条穿越线才不会分属相邻网格边）。

验证：Corral Riches 整图 35 处下穿全部建成（`underpass check — 35/35 underpasses built, tunnel pieces
105/105 with Tunnel composition (35/35 deep sections below ground), pipes 105/105, power 105/105`），
规划校验 重叠 0 / 无效形状 0，全图建设 0 失败段，grow 后车辆在洞口坡道行驶；截图见
`.forensics/suite/runs/20261226-213312-city-v9corral/shots/`（top / 45° / low / grown）。
