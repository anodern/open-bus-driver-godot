# 乘客舒适度 / 车身 G 与加加速度（2026-12-08）

目标：从车身真实运动采样纵向/横向加速度（g）和纵向加加速度（jerk），用它驱动乘客满意度与
原版急刹车评分（0x0C，−100），并在两套 HUD 上分别显示：经典 UI 用原版刹车指示表的 `Jerk`
指针，现代 UI 用摇杆式圆环 + 中心圆点。

## 1. 数据链路

```
VehicleController.UpdateTelemetry
  LongitudinalAcceleration / LateralAcceleration  (m/s²，速度差分)
        │ 每物理步
        ▼
RouteDriveController.UpdateRideComfort
  TickRideComfort(dt, longAccel, latAccel, ForwardSpeed, grounded)
        │
        ▼
RouteSession.Comfort : RideComfortSampler
  ├─ 低通 / g 换算 / jerk 差分 / 断点过滤
  ├─ 阈值边沿（每次制动只发一次）
  ├─ 满意度 0..100
  └─ ReportHarshBraking → ScoreLedger.AddEvent(ScoreEvent.Collision)  // 0x0C
        │
        ▼
GameHudSnapshot.LongitudinalG / LateralG / JerkMs3 / RideSatisfaction
  ├─ ClassicHudView.ApplyBrakeIndicator  (ghud id 210 "Jerk" 指针)
  └─ RideComfortRing                     (现代 UI 左上角圆环)
```

`RouteSession.TickRideComfort` 在 `Session.Tick` 之后调用，因此 0x0C 的 5 秒锁已经先推进。
采样器本身不持有评分策略；锁、终局拒绝、监狱线过滤都在 `RouteSession` / `ScoreLedger` 内。

## 2. 采样与滤波

| 量 | 实现 |
|---|---|
| 纵向/横向加速度 | `VehicleController.LongitudinalAcceleration` / `LateralAcceleration`（每物理步由速度差分得到） |
| 低通 | 一阶 EMA，`AccelFilterTauSeconds = 0.08 s` |
| 1 g | `9.80665 m/s²` |
| jerk | 滤波后纵向加速度的差分 `(a_n − a_{n−1}) / dt`，再用 `JerkFilterTauSeconds = 0.12 s` 一阶 EMA |
| 断点过滤 | 单步 \|a\| > `MaxPlausibleAccelerationMs2 = 3 g`、非有限值或 `grounded = false` 时重置滤波器并丢弃该样本；传送、车辆切换、碰撞冲量不会误判成急刹车 |
| 反向保护 | 急刹车只在 `ForwardSpeed ≥ MinHarshBrakingSpeedMs = 2 m/s` 且纵向减速度达标时触发 |

采样结构 `RideComfortSample` 同时给出 `LongitudinalG/LateralG/JerkMs3/Satisfaction`、
`HarshBraking`、`LateralThresholdExceeded`、`JerkThresholdExceeded`、`DiscontinuityIgnored`。

## 3. 阈值（项目标定）

| 常量 | 值 | 含义 |
|---|---|---|
| `HarshBrakingThresholdG` | 0.35 g ≈ 3.43 m/s² | 计入原版 0x0C 的急刹车阈值 |
| `HarshBrakingReleaseG` | 0.22 g | 迟滞释放；一次持续制动只计一次 |
| `LateralComfortThresholdG` | 0.25 g | 横向舒适阈值（只扣满意度，不直接扣分） |
| `JerkComfortThresholdMs3` | 2.5 m/s³ | 纵向 jerk 舒适阈值（只扣满意度） |
| `MinHarshBrakingSpeedMs` | 2 m/s ≈ 7 km/h | 低速挪车/刹停不计急刹 |
| `MaxPlausibleAccelerationMs2` | 3 g | 单步加速度合理上限，超过视为断点 |

阈值是项目标定，不是原版取证常量。原版只提供 0x0C 的 HUD 文本
（`@@ui_intensive_braking@@`）、−100 分与 0.2/0.4 质量条扣减；"多大减速度算急刹"由本项目决定。

## 4. 乘客满意度

- 初始 100；每次急刹车边沿 −10。
- 舒适阈值内，每秒恢复 `SatisfactionRecoveryPerSecond = 1.5`。
- 超过横向阈值：每秒扣 `( |latG| − 0.25 ) × 40`。
- 超过 jerk 阈值：每秒扣 `( |jerk| − 2.5 ) × 2`。
- 结果 clamp 到 `[0, 100]`。
- 满意度只影响表现（现代圆环外圈、颜色与读数）；计分仍只由 0x0C 触发，避免同一事件被重复扣分。

## 5. 评分：原版急刹车 0x0C

`ScoreEvent.Collision` 是原版 `add_score` 的 0x0C 事件：−100 分、质量条 −0.2/−0.4，HUD
描述 token 就是 `@@ui_intensive_braking@@`。此前项目只把 0x0C 接给 AI 车辆碰撞；本次新增
`RouteSession.ReportHarshBraking`，用同一事件计分：

- 每次制动过程（迟滞 latch）只发一次；
- 与碰撞共用 `CollisionLockSeconds = 5 s` 的 actor 锁，5 秒内碰撞/急刹不会叠加计分；
- 监狱线策略过滤 0x0C，返回 false 且不武装锁；
- 终局后不再采样/计分；
- `RouteSessionEventType.HarshBraking` 供玩法层/HUD 显示提示；
- `ScoreLedger` 的 0x0C 计数/分值进入结算的 "collisions" 分项（同一原版事件族）。

日志/提示示例：`急刹车（0.42 g，jerk -8.1 m/s³）：驾驶罚分 -100`。

## 6. UI

### 6.1 经典 UI（`g_ui_style=classic`）

`ghud.sii` 的 `Jerk` 指针（id 210，作者坐标 776..896）改由
`GameHudSnapshot.LongitudinalG` 驱动：

```
decelerationG = max(0, -LongitudinalG)
fraction      = clamp(decelerationG / 0.4 g, 0, 1)
```

0 = 最左（绿），0.4 g 及以上 = 最右（红）。指针仍按原版 16×48 标记区裁剪并沿刹车刻度条移动。
`ClassicBrakeFullScaleG = 0.4f` 写在 `ClassicHudView`，使 0.35 g 急刹阈值落在红色区段。

### 6.2 现代 UI（`g_ui_style=modern`）

`RideComfortRing`（`src/ui/Hud/RideComfortRing.cs`）由 `GameHudView` 挂在左上角：

- 圆环半径映射 ±1 g；中心圆点位置 = `(latG, −longG) × (R / 1 g)`，前向朝上、右向朝右，
  制动时圆点向下；
- 紧凑尺寸 150×152 设计像素、**透明背景**（只画半透明环形表面与文字，不画面板卡片）；圆点
  超出环半径时按最大半径 clamp；
- 内圈红环 = 0.35 g 急刹阈值，外层刻度每 45°；
- 外圈弧 = 满意度 0..100%，颜色绿 >70、黄 35..70、红 <35；
- 颜色：正常绿、横向/jerk 超限或满意度 ≤70 琥珀、急刹阈值/合成 G ≥0.56 g/满意度 ≤35 红；
- 底部只画语言中性的 `G ±0.00`、`J ±0.0`、`NN%`，不需要新增 i18n 键；
- 结算/无会话时隐藏；经典 HUD 模式下 `GameHudView` 整体隐藏，因此圆环不会出现。

## 7. 验证

| 测试 | 结果 |
|---|---|
| `dotnet run --project tools/BusDriver.Smoke -- --ride-comfort-tests` | **36 checks PASS**（g 换算/低通、jerk、迟滞单次、断点丢弃、横向满意度、会话 0x0C/5 s 锁、监狱过滤、终局、Reset） |
| `BUSDRIVER_UI_HUD_SELFTEST=1` + `UiGameHudTest.tscn` | **50 checks PASS**（新增圆环创建/跟随快照/圆点 clamp/行驶可见/结算隐藏） |
| `BUSDRIVER_CLASSIC_SELFTEST=1` + `ClassicUiPreview.tscn` | **336 checks PASS**（刹车指针按 `LongitudinalG=−0.10` 落在 804，裁剪不变） |
| `BUSDRIVER_ROUTE_SELFTEST=1` + `RouteDriveTest.tscn` | **PASS**，schoolbus2 总分仍 2140（自检用传送，断点过滤未误扣分） |

截图（不入库，`recon/` 已 gitignore）：`recon/comfort/modern-hud-g-ring.png`（现代圆环
1920×1080）、`recon/comfort/classic-hud-brake-g.png`（经典 `Jerk` 指针在 25% 刻度，对应
−0.10 g）。

## 8. 限制

- 只把纵向减速度接入 0x0C；横向/jerk 超限只影响满意度，不直接扣分（原版 0x0C 文本是
  "intensive braking"，没有横向打分证据）。
- jerk 只取纵向；横向 jerk 未参与满意度。
- 满意度是舒适度表现层，不写存档、不进入最终分数；结算分项仍按 0x0C 事件族统计。
- 阈值/滤波常数是项目标定，后续可按车型（客车/卡车/纯电）数据化。
- 现代圆环固定在左上角，未接移动端紧凑布局的独立避让；移动端由 `TouchControlsOverlay`
  负责 `VehicleInfoCard`/`RouteAdvisorView` 的紧凑重排，圆环目前保持桌面位置。
