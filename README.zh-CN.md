# QSplitBench · 量化矩阵异构计算基准

[Windows x64 下载](https://github.com/xici001/QSplitBench/releases/latest) · [English](README.md) · [九次实机测试](docs/results.md) · [测量原理](docs/method.md)

**把同一个量化矩阵交给 CPU 和 GPU 一起算，究竟能快多少？** 选取 GGUF 中的一层，或者直接使用内置矩阵。程序分别测试 CPU、GPU 和多种分工比例，再用独立的一批数据复测候选方案。

![内置矩阵的实际运行界面](docs/desktop-zh.png)

截图使用 72 MiB 的内置 Q4_K 矩阵。[对应的原始计时记录](docs/runs/desktop.json)可供复核。

## 如何使用

1. 完整解压 [Windows 便携包](https://github.com/xici001/QSplitBench/releases/latest)，保留随附的 DLL，打开 `QSplitBench.exe`。无需另装 .NET，也无需下载模型。
2. 暂停其他高负载任务，保持电源模式不变。点击「开始测试」，先看内置矩阵的结果。
3. 想测自己的模型，切换到「本地 GGUF 文件」，打开文件并选择一个张量。程序只读文件目录和选定的权重范围。
4. 移动鼠标查看曲线上不同分工比例的耗时。可另存 JSON 原始记录、CSV 表格和 PNG 截图。输出文件使用新名称。

需要 Windows x64、支持 Direct3D 11 功能级别 11.0 的图形硬件和系统着色器编译器。支持 AVX2/FMA 的 CPU 使用向量化内核，其余使用标量实现。实体显卡目前实测过 Radeon 8060S。WARP 软件渲染器只用于正确性测试。

## 怎样解读结果

- **蓝线**是不同分工的端到端耗时，包含提交、同步和结果回读。横轴越靠右，CPU 承担的输出行越多。
- **紫线和绿线**是 CPU 线程耗时和 GPU 着色器耗时。两者可以重叠，不能直接相加。
- **顶部三张卡片**来自独立复测，显示中位耗时与 P95。搜索曲线上的最低点可能在复测时失去优势。
- **加速比**等于较快单设备的中位耗时除以协同中位耗时。达到 1.03 倍且 95% 自助法区间下界高于 1.02 倍时才推荐协同。这个门槛是工具的保守选择。
- **相对 L2 误差**衡量输出向量与双精度参考结果的差异。每轮都检查所有行，出现异常则中止。

## 实机数据

在 Ryzen AI Max+ 392 与 Radeon 8060S 上，每个真实 GGUF 张量分别启动三个独立进程测量。每次搜索后再做 51 轮对照。

| 张量格式 | 输出行 × 输入列 | 三次协同加速比 | 推荐协同次数 |
| --- | ---: | --- | ---: |
| Q4_K | 19,968 × 6,656 | 1.103×、1.078×、1.108× | 2 / 3 |
| Q4_0 | 6,656 × 33,280 | 0.613×、1.105×、0.745× | 0 / 3 |
| Q8_0 | 1,280 × 5,120 | 0.909×、0.980×、1.035× | 0 / 3 |

这里同时改变了矩阵尺寸和量化格式，不能单独归因于某种格式。每次测试只测一个已驻留的矩阵和固定的合成输入向量，不计入加载和输入上传。**不能把行比例照搬成推理框架的卸载层数，也不能用它推算整个模型每秒生成多少词元。**

## 命令行

```powershell
.\qsplit.exe devices
.\qsplit.exe selftest --gpu
.\qsplit.exe run --type Q4_K --rows 16384 --cols 8192 --out trial
.\qsplit.exe list .\model.gguf
.\qsplit.exe run --gguf .\model.gguf --tensor blk.0.ffn_gate.weight --rounds 15 --holdout 51 --out gate
```

省略 `--tensor` 时选择文件内最大且符合要求的矩阵。`--adapter` 选择显卡，`--threads` 固定 CPU 线程数。`--out trial` 会生成 `trial.json` 和 `trial.csv`。JSON 和 CSV 包含硬件型号、矩阵尺寸和计时，排除模型路径、张量名与权重内容。分享截图前请检查可见字段。

支持小端 GGUF v2/v3 的 Q4_K、Q4_0、Q8_0 二维矩阵，允许尾部维度为 1。单个张量最多 256 MiB，行数范围为 32 至 65,535，列数最多 65,536。不支持直接运行整个模型或多专家堆叠张量。

从源码构建需 .NET 10 SDK。Windows 下执行 `dotnet run -c Release --project src/Desktop` 打开界面，`.\scripts\build.ps1` 生成发行包并测试。压缩包未签名，可用 `Get-FileHash` 对照发布页的 `SHA256SUMS.txt`。

[源码与测试](README.md#implementation) · [提交问题](https://github.com/xici001/QSplitBench/issues/new) · [MIT 许可](LICENSE)
