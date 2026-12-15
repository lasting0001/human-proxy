# human-proxy · 中国象棋拟人代理

> 一句话：架在棋软和 UCI 引擎之间的**拟人决策代理**——它不再把引擎的 `bestmove` 直接吐出来，而是按「棋谱先验 × 引擎打分 × 温度采样」重新决定落子，让机器下得像人，而不是像引擎。

```
棋软(GUI) ──UCI──▶ human-proxy.exe ──UCI──▶ Pikafish(内置引擎)
                     │
                     └─ 内嵌 棋谱先验(开局库 92,390 条 + 特征模型) / 参数 / 采样器
```

## 它解决什么问题

引擎的"机器味"来自四个可观测特征，全部来自"决策分布"而不是棋力：

| 机器味 | 拟人代理的做法 |
|---|---|
| 同局面永远同一手 | 温度采样：同局面给出人类式的 2~3 手分布（实测熵 1.2~1.4 bit） |
| 每步损失恒为 0 | 允许少量次优/失误（Level 70 实测 ACPL ≈ 30cp） |
| 没有风格 | `HumanStyle` 调节稳健↔激进 |
| 开局背谱/开局怪手 | 开局库给出人类偏好作为先验，不照谱照搬 |

## 快速开始

1. 下载 `human-proxy-v0.1.5.zip` 并解压到任意目录（内含 `human-proxy.exe`、`human-proxy.ini`、内置 Pikafish 引擎与权重、`使用说明.txt`，解压即用，无需再配置引擎路径）。
2. 棋软里添加 UCI 引擎，路径指向解压目录里的 `human-proxy.exe`。
3. 引擎设置里可见 `HumanProxy / HumanLevel / HumanStyle / HumanNoise` 四个拟人参数、`EngineDepth / ResponseDelayMinMs / ResponseDelayMaxMs` 三个出招控制参数，以及内置引擎的全部原厂选项。
4. 引擎路径可用 ini 的 `[engine] Path` 或 UCI 选项 `HumanEnginePath` 指定（不给则自动在 exe 同目录、`内置引擎\`、上级目录查找 `Pikafish*.exe`）。

无需安装任何运行时（除 Windows 自带的 .NET Framework 4.x）。

## 四个拟人参数

| 选项 | 默认 | 含义 |
|---|---|---|
| `HumanProxy` | true | 总开关。关 = 完全直通引擎（用于对照/排障） |
| `HumanLevel` | 70 | 拟人总强度：0 几乎等同引擎，100 最像人（实测 ACPL 55cp ≈ 人类大师基线 52cp） |
| `HumanStyle` | 50 | 棋风：0 稳健 ↔ 100 激进，50 严格中性 |
| `HumanNoise` | 30 | 随机性/失误率：尾部采样概率 = 0.35 × Noise% |

> 只有这 3 个调效果参数是有意的：拟人的可感知维度只有"多接近最优/偏好什么棋/多不可预测"三轴，再加参数只会互相打架。

## 出招控制参数（v0.1.3 起，v0.1.4 增加时限保护）

| 选项 | ini 键 | 默认 | 含义 |
|---|---|---|---|
| `EngineDepth` | `[engine] Depth` | 0 | 内置引擎搜索深度上限（0 = 不限制，1..64）。>0 时给引擎 `go` 追加 `depth N`，棋软自带更小的 `go depth` 时取较小值；`go infinite` 不受影响，仍等 `stop` 结束。拟人模式与直通模式都生效 |
| `ResponseDelayMinMs` | `[proxy] ResponseDelayMinMs` | 0 | 每次回 `bestmove` 前的额外随机延时下界 t1（ms，0..60000） |
| `ResponseDelayMaxMs` | `[proxy] ResponseDelayMaxMs` | 0 | 每次回 `bestmove` 前的额外随机延时上界 t2（ms，0..60000） |

- 每步实际延时 = `ResponseDelayMs`（固定基础，默认 0）+ `[t1, t2]` 内的均匀随机整数毫秒（闭区间）。`t1 > t2` 时自动按 `[t2, t1]` 处理。
- 随机延时对所有返回路径生效（拟人、直通、无引擎降级、回退着法），在写出 `bestmove` 之前等待。
- **时限保护（v0.1.4）**：每步总耗时（引擎搜索 + 额外延时）不超过棋软时限 − 300ms（内部再预留 60ms 收尾）。`go movetime T` 以 T 为时限；`go wtime/btime` 以行棋方剩余时钟为时限。搜索预算与延时预算从总预算中拆分，剩余时间不够时自动截断延时（不足 30ms 搜索空间时延时直接为 0），不会因额外延时把棋软时钟拖超时。
- **`stop` 立即响应（v0.1.4）**：搜索中或延时等待中收到 `stop`，立即中断等待并马上回 `bestmove`；`go` 后紧跟着 `stop`（早于引擎开始搜索）也会立即出招，不会挂死。`quit` 同样会立即中断等待。

## 实测数据（299 个真实局面 + 自对弈）

| 指标 | 人类大师基线（同深度实测） | Level 100 | Level 70 | Level 40 |
|---|---|---|---|---|
| 平均每步损失 ACPL | 51.6 cp | 55.0 | 29.6 | 4.2 |
| 损失 p90 | 65 cp | — | 93 | — |
| 决策熵 | 0.87~1.32 bit（开局实测） | 1.78 | 1.36 | 2.16 |
| 大失误(>200cp) 占比 | 3%~8%（文献/经验） | 7.8% | 5.8% | 0% |
| 非法手 / 超时 | — | 0 / 0 | 0 / 0 | 0 / 0 |

## 目录结构

```
human-proxy.exe          交付物（单文件，1.33 MB，零外部依赖）
human-proxy.ini          可选配置（示例见 human-proxy.ini.example）
README.md                本文件
使用说明.md              面向使用者的完整手册（含排错）
build.bat                一键构建（系统自带 .NET Framework 4.x 编译器）
build_cs.bat             参考脚本（上一版项目遗留，仅作编译方式参考）
cs\                      C# 源码（8 个模块）
tools\                   离线数据管线与测试脚本（Python 3）
data\                    book.bin / prior.txt / selftest.txt / report.json / positions.txt
内置引擎\                 Pikafish + NNUE
原始棋谱数据\              MoonRiver Masters OCGDB 棋谱库
docs\技术设计文档.md      架构、协议、算法、测试方案（设计基线）
docs\版本发布文档.md      版本记录、构建信息、实测指标、已知限制
```

## 构建

```bat
python tools\build_data.py        :: 生成 data\book.bin / prior.txt / selftest.txt（约 3 分钟）
build.bat                          :: 编译 + 自检
build.bat clean                    :: 清理后重建
```

`build.bat` 只用系统自带的 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\` 编译器，不依赖 SDK/NuGet/MSBuild。

## 测试

```bat
dist\human-proxy.exe --selftest                    :: 21 项白盒（perft / 哈希 / 规则 / 库 / 特征 / 采样）
dist\human-proxy.exe --diag                        :: 环境与资源体检
dist\human-proxy.exe --calibrate data\positions.txt 250   :: 参数标定（ECPL/熵/P(人类手)）
python tools\uci_client.py smoke --exe dist\human-proxy.exe           :: 协议契约
python tools\uci_client.py game  --exe dist\human-proxy.exe --games 2 --movetime 300
python tools\analyze_trace.py dist\trace.log       :: 拟人度指标（ACPL/熵/失误率）
```

perft(1..3) = 44 / 1920 / 79666，走法生成与 Python 参考实现逐项一致。

## 棋软兼容性加固（v0.1.1）

针对「揭棋连线界面 V3.6.5（Qt）」报“引擎未在预期时间内响应”的根因修复与加固：

- **stdin 改为原始管道轮询读取**：不再使用 .NET `Console.In.ReadLine` / `Stream.Read` 阻塞读（实测在该 Qt 棋软启动下，首条 `uci` 之后阻塞读收不到棋软后续写入）；改为 `DuplicateHandle` 复制非继承 stdin 句柄 + `PeekNamedPipe` 轮询 + `ReadFile`。
- **输出行尾默认 `\r\n`**（兼容 Delphi/VC 手写管道与 Qt 棋软）；`HUMAN_PROXY_EOL=lf`（或旧名 `HULAI_EOL=lf`）可强制切回 LF；握手后 2s 无任何命令会用另一种行尾重发一次 `uci` 响应。
- **握手路径零磁盘 I/O**：日志改为后台队列异步落盘；棋谱/先验加载与内置引擎启动放到后台初始化线程，协议循环立即就绪。
- **`isready` 最多等初始化 0.8s**（棋软超时为 3s），超时也先回 `readyok`；`uci` 最多等 1.5s 取内置引擎选项，超时先回不带引擎选项的 `uciok`；`ucinewgame` 早到记账、引擎就绪后补发；`go` 对上一轮搜索只做 500ms 限时 join。
- **句柄隔离**：启动内置引擎前清掉 stdin/stdout/stderr 的 `HANDLE_FLAG_INHERIT`，避免引擎继承棋软协议管道。
- **stdin 字节容错**：自动识别并剥离 UTF-8 BOM / UTF-16LE·BE BOM；UTF-8 解码失败回退系统 ANSI（GBK）；支持无换行结尾的命令；日志记录首批 stdin 原始字节 hex（`75 63 69 0a`=`uci\n`）。
- **stderr 默认静默**：`HUMAN_PROXY_VERBOSE=1` 时把协议收发同时写 stderr 与日志；stdout 无效时自动改走 stderr。
- **不转发坏 FEN**：收到的 FEN 本地解析失败时不原样转发给内置引擎（避免 Pikafish 因非法 FEN 退出），改用代理当前合法 FEN。

## 思考过程信息显示（v0.1.2 起）

代理现在会把内置引擎搜索期间的主变 `info` 行实时转给棋软，棋软的「深度 / 评分 / 时间 / NPS / 缓存 / PV」面板与直连引擎时一致：

- 只转 `multipv 1`（主变），并去掉 `multipv 1` 字段，格式与引擎默认输出完全相同；
- `depth / score / nodes / nps / hashfull / time / pv` 全部保留，拟人模式与直通模式都生效；
- 旧搜索收尾不会污染新一轮的信息（按搜索 ticket 隔离），`bestmove` 之后不再有残留 `info`；
- 注意：面板里的评分与 PV 来自内置引擎，最终落子由拟人采样决定，可能与 PV 首选不同——这是拟人的预期行为，不是显示错误。

老版本升级后需重启棋软或重新加载引擎进程，正在运行的旧进程不会自动替换。

## 搜索深度上限与随机出招延时（v0.1.3 起，v0.1.4 时限/stop 修复）

- **搜索深度**：`EngineDepth`（UCI 选项）/ ini `[engine] Depth`（默认 0=不限）。设为 N 后每步给引擎 `go` 追加 `depth N`，到达深度立即返回，适合"固定深度、弱化引擎计算量"的人机场景；`go depth D` 时取 `min(D, N)`，`go infinite` 保持原语义。
- **随机延时**：`ResponseDelayMinMs` / `ResponseDelayMaxMs`（UCI 选项与 ini 同名），每次写 `bestmove` 前额外等 `[t1,t2]` 毫秒的均匀随机时间，再叠加原有固定 `ResponseDelayMs`；拟人/直通/降级回退路径全部生效。
- **时限保护（v0.1.4）**：代理为每轮 `go` 建立独立会话并计算硬截止时间 `go收到时刻 + 时限 − 300ms − 60ms`；总预算先扣计划延时再给引擎，剩余时间不足时延时自动缩短到 0。直通模式在时钟制下会把行棋方时钟扣掉计划延时再传给引擎，避免"引擎按满时钟思考 + 代理再加延时"导致超时；`wtime/btime=0` 也不再原样传给引擎（按 1ms 处理）。
- **`stop` 响应（v0.1.4）**：每轮会话带取消事件，`stop`/`ponderhit` 立即置位并唤醒引擎等待与延时休眠，马上输出 `bestmove`；早到的 `stop`（早于引擎收到 `go`）由搜索线程在发送前检查并直接走库/先验出招；每轮只回一条 `bestmove`。
- `tools/uci_client.py smoke` 已覆盖：选项声明、深度上限、延时落在时限 −300ms 内、短 `movetime` 延时被截断、直通模式延时、延时等待中 `stop` 立即出招、搜索中/立即 `stop`、连续两次 `go`。

## 已知限制

- 只支持 UCI，不支持 UCCI 协议引擎接口。
- 不支持 pondering（启动时强制 `Ponder=false`）。
- `MultiPV` 由代理接管（按 Level 自动设定 6~16），GUI 里设的值仅在更大时生效；思考信息只向外显示主变（multipv 1），副变仅用于内部采样。
- 内置引擎崩溃会自动重启（3 次），重启耗尽后降级为"仅库+先验"出招。

## 使用边界（重要）

本工具用于人机娱乐、教学演示、引擎行为与拟人化研究。**请勿**用于在线对弈平台伪装真人作弊——那既违反平台条款，也与本项目"让机器更有人味"的技术目的相反。

## 许可与数据来源

- 棋谱：MoonRiver Chinese Chess Hub（`原始棋谱数据/moonrivermasters/数据来源与介绍.txt`）
- 引擎：Pikafish（`内置引擎/uci参数说明.txt` 指向官方 UCI 选项文档）
