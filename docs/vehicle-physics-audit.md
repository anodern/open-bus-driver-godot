# 车辆物理系统审计与修复清单（Godot Jolt）

> 审计与修复日期：2026-12-08
> 适用分支/引擎：Godot 4.8 beta1 + Jolt Physics + .NET 10.0（`src/vehicle/physics/`、`src/vehicle/`）
> 状态图例：`- [ ]` 待修复 / `- [x]` 已修复并通过回归验收
> 总体进度：**14 / 14 全部完成并通过无头回归验收**

---

## 总览清单

| 编号 | 严重度 | 类别 | 问题摘要 | 状态 |
|------|--------|------|----------|------|
| VP-01 | 严重 | 悬架 / Jolt 施力 | 悬架法向力未截断负阻尼吸地，且首帧 `_spring.Length == 0` 产生百万牛砸地冲击；`_wheelLocalPosY` 未同步限幅 | `[x]` |
| VP-02 | 严重 | 接地检测 | `AdaptiveGroundDetection.WheelCastMultiSample` 仅采样前半轮（`z >= 0`）漏掉后半轮，宽胎球扫超出胎面，且 `steerBasis` 符号反转 | `[x]` |
| VP-03 | 严重 | 轮胎纵向求解 | 纵向力未走 Pacejka 曲线（抱死仍有 100% 峰值附着）；60 Hz 下 `forwardSpeedClamp` 放大到 `5.0 m/s`；滑行/发动机制动绕过截断与摩擦圆；`omega == 0` 奇异点反踢轮速 | `[x]` |
| VP-04 | 严重 | 载荷汇聚 | `VehicleController._combinedLoad` 滞后 1 帧且初值为 `1f`，导致首帧/落地帧 `loadContribution` 爆表 | `[x]` |
| VP-05 | 严重 | 坐标 / 遥测 | `VehicleController.UpdateTelemetry` 用 `+Basis.X`（物理左）作 `right`，导致 `LateralAcceleration` 与 `RollAngleDegrees` 符号反转（影响 `RideComfortRing`） | `[x]` |
| VP-06 | 中 | 弹簧 / 阻尼 | `Spring.EvaluateForceFactor` 默认 Smoothstep 在触底处导数为 0（与渐进限位块相反）；`VehiclePresetFactory` 高速阻尼大于低速阻尼 | `[x]` |
| VP-07 | 中 | 多轴转向/制动/辅助 | `SteeringController`/`BrakeController`/`VehicleDrivingSystems` 将所有 `IsSteering` 轴当成前轴，破坏 3 轴后随动转向客车轴距、Ackermann 与比例阀；Ackermann 缺分母保护 | `[x]` |
| VP-08 | 中 | 制动 / ABS / ESC | `BrakeController` 硬编码 `2 * share[i]` 压缩 3+ 轴制动力且每帧堆分配、熄火仍补气、`RelayValveLagSeconds` 未用；ABS 用车体中心速替代单轮地速导致急弯内轮误触发；ESC 自行车模型直接用归一化方向盘代替 `tan(δ)` 且忽略倒车符号；混动排气制动未接 | `[x]` |
| VP-09 | 中 | 防倾杆（ARB） | `VehicleAxle.ApplyAntiRollBar` 除以轮胎半径 `Left.Radius`、在摩擦后才执行不修改 `wheel.Load`、单轮离地突变归零 | `[x]` |
| VP-10 | 中 | 静摩擦锚定 | `WheelController` 静摩擦锚定 `holdGain` 量纲缺 `invDt` 且无阻尼（帧率相关），并混入悬架垂向误差 | `[x]` |
| VP-11 | 中 | Jolt 刚体 / 碰撞 | 车身无低摩擦 `PhysicsMaterialOverride`；`VehicleLoader` 仅加载 `pmc.Collisions[0]` 且自动惯量易失真；`rotationDegrees` 命名实为弧度；`Unstuck()` 未清零速度历史与轮速 | `[x]` |
| VP-12 | 中 | 差速器 / 动力总成 | `DifferentialComponent` 显式阻尼在轻车轮上超稳定上限且污染 `MotorTorque`/`AsrDriveScale`；`Powertrain` 硬编码 `ParkingBrakeEngaged = false` 且倒拖效率方向反 | `[x]` |
| VP-13 | 中 | 挂车 / 铰接 | `TrailerHitchModule` 的 `UseHingeJoint` 把偏航锁成 `0..0`、半挂无偏航限位易 180° 穿模、翻滚硬锁易对抗悬架、未同步气压驻车与脱钩断气应急制动 | `[x]` |
| VP-14 | 低/中 | 车辆加载 / 标定 | `VehicleLoader` 在 `AlignWheels` 和 `AutoCenterOfMass` 之后未重跑 `ScaleSuspensionForMass` 与 `wheel.ApplyPreset()`；`ScaleSuspensionForMass` 未同步阻尼与 `NominalLoad`、3+ 轴仅均分 | `[x]` |

---

## 详细修复记录

### VP-01 悬架首帧砸地冲击与负阻尼吸地力
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/wheel/WheelController.cs`
  - `src/vehicle/physics/VehicleSpawnHelper.cs`
- **已实施修改**：
  1. 在 `WheelController.ApplyPreset()`、`_Ready()` 及新增的 `ResetSuspensionState()` / `ResetRuntimeState()` 中正确初始化 `_spring.Length`、`_spring.PrevLength` 和 `_wheelLocalPosY`，并在 `VehicleSpawnHelper.PlaceAtRest` / `PlaceReplacementAt` 中将车轮初始化到 `RestCompression` 压缩位，彻底消除首帧 `-13 m/s` 虚假回弹与百万牛级砸地冲击。
  2. `UpdateSpringAndDamper` 仅对截断后的单边法向力 `Load = Max(springForce + damperForce, 0)` 调用 `body.ApplyForce`，消除负阻尼吸地力；对极端横向路缘法线（`normal.Dot(up) < 0.25`）回退至悬架 `up` 方向。
  3. 限幅 `_spring.Length` 后同步回写 `_wheelLocalPosY = -_spring.Length`。

---

### VP-02 `AdaptiveGroundDetection.WheelCastMultiSample` 半圆采样方向与宽度越界
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：`src/vehicle/physics/wheel/AdaptiveGroundDetection.cs`
- **已实施修改**：
  1. 采样基准改为 `-up * sampleRadius` 绕 `right` 扫掠 `[-90°, +90°]`，完整覆盖底部半圆 `z ∈ [-R, +R]`（前后胎面均检测）；宽胎模式 `sampleRadius = Max(radius - castRadius, 0)`，确保球扫外包络不越出轮胎外径。
  2. `steerBasis` 取 `-Mathf.DegToRad(steerAngleDeg)`，与 `WheelController.GetSteeredBasis` 转向符号一致。
  3. 缓存并复用 `_rayParams`（`PhysicsRayQueryParameters3D`），减少逐帧分配。

---

### VP-03 纵向轮胎力模型、60 Hz 滑移率下限、摩擦圆及零速奇异点
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：`src/vehicle/physics/wheel/WheelController.cs`
- **已实施修改**：
  1. `forwardSpeedClamp` 改为步长无关常量 `1.5f` m/s，消除 60 Hz 下放大到 `5.0 m/s` 的帧率耦合。
  2. 纵向可用附着力在超过峰值滑移 `peakSlip` 后接入 `_friction.Evaluate(absFilteredForwardSlip)`，使抱死/重度打滑按 Pacejka 曲线降峰。
  3. 区分正功驱动与制动、滑行、发动机倒拖。合成滑移后再次按 `forwardForceClamp`/`sideForceClamp` 约束动态力（纯侧滑时仅单独限幅纵向分量，避免浮点残差清零侧向力），并在施力前将动态与静摩擦合力限制在摩擦椭圆内。低速锁止轮以实际接触点速度平滑接管滑移滤波留下的力，避免弯中停稳后反向横摆。
  4. 修复 `|omegaBeforeTorque| < 1e-6f`（接地与腾空）的零速奇异点，静止车轮受制动/滚阻时不再被单帧反踢。
  5. 修正 `CounterTorque` 上限为 `inertia * absAngularVelocity * invDt`，并新增只读 `ForwardSpeed` 供 ABS 读取单轮地速。

---

### VP-04 `_combinedLoad` 两阶段实时汇总
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/VehicleController.cs`
  - `src/vehicle/physics/wheel/WheelController.cs`
- **已实施修改**：将 `WheelController.Step` 拆分为 `StepSuspension` 和 `StepFriction` 两阶段（保留原 `Step` 兼容封装）。`VehicleController._PhysicsProcess` 先执行全轮 `StepSuspension` → 汇总当帧 `_groundedWheelCount` → 空中切扭 → 结算防倾杆载荷转移 → 汇总当帧 `_combinedLoad` → 再执行全轮 `StepFriction`，消除 1 帧滞后与落地帧 `loadContribution` 爆表。

---

### VP-05 遥测 `LateralAcceleration` 与 `RollAngleDegrees` 符号修正
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：`src/vehicle/physics/VehicleController.cs`
- **已实施修改**：`UpdateTelemetry` 使用 `Vector3 right = -GlobalTransform.Basis.X.Normalized()`（物理右侧 `-X`），`LateralAcceleration` 为右向正，`RollAngleDegrees = RadToDeg(Atan2(-right.Y, up.Y))` 为向右倾为正，与文档注释和 `RideComfortRing` 完全一致。

---

### VP-06 弹簧渐进曲线与减振器高速卸荷特性
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/wheel/Spring.cs`
  - `src/vehicle/physics/VehiclePresetFactory.cs`
- **已实施修改**：
  1. `Spring.EvaluateForceFactor` 改为严格凸渐进曲线 `0.85c + 0.50c²`（`f(0)=0`、`f(0.35)=0.359` 贴合静载压缩，导数从 `0.85` 单调递增到触底 `1.85`，不再在触底处变平）。
  2. `VehiclePresetFactory` 调整所有车轮预设的阻尼参数满足高速卸荷（`DamperBumpFast < DamperBumpSlow`、`DamperReboundFast < DamperReboundSlow`），同时保留重车硬着陆（7 m 跌落）所需耗散能力。

---

### VP-07 多轴后转向客车的前轴判定与 Ackermann 修复
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/steering/SteeringController.cs`
  - `src/vehicle/physics/brakes/BrakeController.cs`
  - `src/vehicle/physics/aids/VehicleDrivingSystems.cs`
- **已实施修改**：
  1. 统一以 `IsSteering && SteerCoefficient > 0f` 识别前转向轴，排除后反相随动转向轴（如 ETS2 3 轴客车 `tag_steer_coefficient = -0.4`）。
  2. `SteeringController` 按各转向轴到固定轴的距离独立计算 Ackermann 几何，用 `baseAngle > 0` 判定真实弯道内侧轮，并用 `Atan2` + 分母下界 `0.05f` 防止极端转角翻号；自回正力矩仅累加前转向轴侧向力；`ApplyAutoCenter` 改为时间步长无关的指数衰减。

---

### VP-08 制动多轴缩放、GC 消除、空压机联动、ABS 单轮地速与 ESC 公式修复
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/brakes/BrakeController.cs`
  - `src/vehicle/physics/aids/VehicleDrivingSystems.cs`
  - `src/vehicle/physics/VehicleController.cs`
  - `src/vehicle/physics/powertrain/HybridPowertrain.cs`
- **已实施修改**：
  1. `BrakeController` 按 `count * share[i]` 计算轴制动倍率，`1.35` 上限只用于三轴及以上；复用 `_frontMask` 和 `_axleShare`；`_serviceBar` 目标受可用气压限制，并启用 `RelayValveLagSeconds` 继动阀一阶滞后；柴油车熄火（`EngineStalled`）时停止空压机补气。
  2. `VehicleDrivingSystems.ApplyAbs` 用当帧带符号的单轮地速和胎面速度计算制动滑移。接触点地速不超过 0.5 m/s 或整车进入低速退出区间时，沿 0.8 s 的回压斜坡退出 ABS。
  3. `VehicleDrivingSystems.ApplyStabilityControl` 使用前轮平均实际转角 `avgSteerRad` 计算运动学自行车期望横摆率 `-forwardSpeed * Tan(avgSteerRad) / _wheelbase` 并按轮胎物理侧向附着限幅，同时兼容倒车符号。
  4. 为 `HybridPowertrain` 新增 `SetEngineBrakeActive` 并接通 `VehicleDrivingSystems` 与 AMT `ExhaustBrakeRequested`。

---

### VP-09 防倾杆（ARB）单位、载荷转移耦合与单轮离地平滑
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/VehicleAxle.cs`
  - `src/vehicle/physics/VehicleController.cs`
  - `src/vehicle/physics/wheel/WheelController.cs`
  - `src/vehicle/physics/VehiclePresetFactory.cs`
- **已实施修改**：
  1. `ApplyAntiRollBar` 改为使用真实弹簧压缩差（米）乘 `AntiRollBarForce`（N/m），不再除以轮胎半径，并将 `CityBus2Axle` 防倾杆刚度按 N/m 标定为 42000/38000 N/m。
  2. 提前至悬架与摩擦两阶段之间执行，并按单边接触约束同步更新左右轮 `Load`（`ApplyAntiRollBarLoadDelta`），当帧参与轮胎载荷敏感度计算。
  3. 按两侧可用载荷连续拆分成成对转移与压缩侧的半额余量。伸展侧载荷降至零时，压缩侧平滑接续单轮反倾力；两侧载荷为零时反倾力为零。

---

### VP-10 静摩擦锚定增加阻尼、修正量纲与纯切向投影
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：`src/vehicle/physics/wheel/WheelController.cs`
- **已实施修改**：将锚点误差投影到接触切平面（剥离垂向悬架沉降误差），采用步长无关的弹性-阻尼锚定力（`omega_n = 9 rad/s` + 受稳定上限约束的切向阻尼），在坡道驻车与横向推力下保持更小位移且无高频横摆抖动。

---

### VP-11 Jolt 车身低摩擦材质、PMC 多盒体、命名修正与 `Unstuck` 状态重置
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/VehicleController.cs`
  - `src/vehicle/VehicleLoader.cs`
  - `src/vehicle/VehicleCoordinateFix.cs`
- **已实施修改**：
  1. `VehicleController.ConfigureBody` 默认配置低摩擦零弹性 `PhysicsMaterialOverride`（`Friction = 0.1f, Bounce = 0f`）。
  2. 新增 `ApplyBodyColliders`，`VehicleLoader.ApplyPmcCollider` 加载全部有效 `pmc.Collisions` 盒体。
  3. 将 `ApplyBodyCollider` 与 `VehicleCoordinateFix.MapBoxToVehicle` 中的弧度参数重命名为 `rotationRadians` / `vehicleRotationRadians`。
  4. `Unstuck()` 同步重置 `_prevLinVel`、`_prevForwardSpeed`、`_smoothedLongAccel` 及所有车轮运行态（`ResetRuntimeState`）。
  5. SII 车辆加载后按车身包围盒和最终质心设定显式惯量。均匀盒体近似与 PMC 盒体的数量及重叠无关，缺省时使用预设车身尺寸。

---

### VP-12 差速器稳定限幅、动力总成驻车标志与倒拖效率
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/physics/powertrain/DifferentialComponent.cs`
  - `src/vehicle/physics/powertrain/Powertrain.cs`
  - `src/vehicle/physics/powertrain/ElectricPowertrain.cs`
  - `src/vehicle/physics/powertrain/HybridPowertrain.cs`
  - `src/vehicle/physics/VehicleController.cs`
- **已实施修改**：
  1. 所有动力路径都向 `DifferentialComponent.Distribute` 传入实际 `dt`，以 `0.45 * min(Ia, Ib) / dt` 限幅锁止阻尼。轮间耦合扭矩独立参与轮速求解，ASR 与动力能量账本使用动力源扭矩。单轮削扭时差速耦合保持成对。
  2. `Powertrain.Update` 向 `TransmissionStepInput` 传入驻车状态，倒拖按 `outputTorque * _finalDrive / efficiency` 折算。熄火静止时以实际驱动轮转速计算输出轴边界，随车速升高平滑过渡到路速边界。

---

### VP-13 挂车 / 铰接模块关节限位与制动同步
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：`src/vehicle/physics/trailer/TrailerHitchModule.cs`
- **已实施修改**：
  1. 用两车局部坐标分别建立关节参考系。半挂偏航默认限于 ±1.45 rad，铰接客车限于 ±0.87 rad，翻滚默认允许 ±0.08 rad。已偏转的挂车仍以两车对正为零角，超过限位时拒绝挂接。
  2. 显式指定的挂车可在两车就绪后自动挂接；手动挂接时若旧挂车已超出范围或已被占用，自动回退搜索范围内其他挂车。挂接时同步气压驻车请求，脱钩时清除从动踏板并施加应急弹簧制动。

---

### VP-14 车辆加载后重标定悬架与阻尼同步
- [x] **状态：已修复（2026-12-08）**
- **涉及文件**：
  - `src/vehicle/VehicleLoader.cs`
  - `src/vehicle/VehiclePresetBuilder.cs`
- **已实施修改**：
  1. 用非负最小范数求解各轴静载，同时满足整车重量和纵向力矩平衡。质心超出轴距时投影到最近的支承点。初始保留预设承载余量，几何或质量变动后按轴荷比例双向缩放弹簧和载荷容量，并更新 `TireModel.NominalLoad`。阻尼按 $\sqrt{(m_{\text{new}}/m_{\text{old}})(k_{\text{new}}/k_{\text{old}})}$ 缩放。
  2. `VehicleLoader.LoadFromSii` 在 `AlignWheels` 和 `AutoCenterOfMass` 之后回写轴几何、重跑 `ScaleSuspensionForMass` 并刷新各轮 `ApplyPreset()`，再执行 `PlaceAtRest`。

---

## 回归验收结果（2026-12-08）

| 验收项 | 结果 | 关键指标 |
|--------|------|----------|
| `dotnet build "Bus Driver.csproj"` | **PASS**（0 错误） | .NET 10.0 构建通过 |
| `scenes/dev/VehicleDynamicsTest.tscn`（60 Hz 无头） | **14 / 14 PASS** | 弯道刹停、驻车侧推和刹停点头均通过原阈值 |
| `scenes/dev/VehicleSystemsTest.tscn`（60 Hz 无头） | **96 / 96 PASS** | 新增 7 项检查，覆盖单轮 ASR、差速限幅步长、制动分配、ABS、单轮离地和悬架标定 |
| `scenes/dev/Ets2CoachDriveTest.tscn`（`BUSDRIVER_ETS2_DRIVE_SELFTEST=1`） | **37 / 37 PASS** | 3 轴后随动转向客车（MAN Lion's Coach）接地、行驶、车轮动画与刹车点头全通过 |
| `scenes/dev/ElectrifiedPowertrainTest.tscn`（60 Hz 无头） | **20 / 20 PASS** | 落地恢复 E4、斜坡驻车 E5、空压机 E6、加载车身显式惯量 E9、并联混动 H1–H6 |
| `scenes/dev/TractorTrailerTest.tscn`（`BUSDRIVER_TRAILER_SELFTEST=1`） | **PASS** | 自动挂接、驻车同步、脱钩应急制动、偏转重挂、绝对偏航限位 |
| `scenes/dev/TransmissionTest.tscn`（60 Hz 无头） | **207 / 207 PASS** | 12 组变速系统验收 |
| `scenes/dev/VehicleLoadTest.tscn`（`BUSDRIVER_LOAD_TEST_SELFTEST=stall`，`vehicle/driveable/xmq6127mt.sii`） | **PASS** | 发动机保持熄火，车轮与车速保持在阈值内，ASR 无介入 |
| `dotnet run --project tools/BusDriver.Smoke -- --ride-comfort-tests` | **36 / 36 PASS** | 无头核心编译与乘客舒适度采样全通过 |
