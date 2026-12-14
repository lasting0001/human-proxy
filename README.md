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

1. 把 `dist\human-proxy.exe` 放到任意目录（建议与引擎同级或同级 `内置引擎\`）。
2. 棋软里添加 UCI 引擎，路径指向 `human-proxy.exe`。
3. 引擎设置里可见 `HumanProxy / HumanLevel / HumanStyle / HumanNoise` 四个拟人参数，以及内置引擎的全部原厂选项。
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
human-proxy.exe          交付物（单文件，1.32 MB，零外部依赖）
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

## 已知限制

- 只支持 UCI，不支持 UCCI 协议引擎接口。
- 不支持 pondering（启动时强制 `Ponder=false`）。
- `MultiPV` 由代理接管（按 Level 自动设定 6~16），GUI 里设的值仅在更大时生效。
- 内置引擎崩溃会自动重启（3 次），重启耗尽后降级为"仅库+先验"出招。

## 使用边界（重要）

本工具用于人机娱乐、教学演示、引擎行为与拟人化研究。**请勿**用于在线对弈平台伪装真人作弊——那既违反平台条款，也与本项目"让机器更有人味"的技术目的相反。

## 许可与数据来源

- 棋谱：MoonRiver Chinese Chess Hub（`原始棋谱数据/moonrivermasters/数据来源与介绍.txt`）
- 引擎：Pikafish（`内置引擎/uci参数说明.txt` 指向官方 UCI 选项文档）
