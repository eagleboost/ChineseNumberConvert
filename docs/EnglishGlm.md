# EN_To_Arabic_Glm 优化思路

## 1. 接口

方法路径：

```text
ChineseNumberConvert.NumberConvert.EnglishToArabicImpl.ConvertEnglishToArabic_Glm
```

调用示例：

```csharp
long value = NumberConvert.EnglishToArabicImpl.ConvertEnglishToArabic_Glm(
    "seventy-two million, five hundred and forty thousand, three hundred and eighty-eight");

// value == 72540388
```

实现文件：

- `ChineseNumberConvert/NumberConvert.EnglishToArabic.Glm.cs`（新文件，实现本体）
- `ChineseNumberConvert/Benchmark.cs` 新增 `EN_To_Arabic_Glm`
- `ChineseNumberConvert.Tests/EnglishNumberTests.cs` 新增 `EnglishToArabicGlmTest`
- `ChineseNumberConvert/ChineseNumberConvert.csproj` 新增文件嵌套项

另外顺带修正了 `ChineseNumberConvert/NumberConvert.ChineseToArabic.Glm.cs` 中查找表的存放位置，原因见第 9 节。

## 2. 目标

要求：

- 支持英文数字转阿拉伯数字
- 尽可能快
- 每次调用零堆分配
- 不改变原有英文数字转换方法的语义

支持范围与现有英文实现一致：`zero` ~ `nineteen`、`twenty` ~ `ninety`、`hundred`、`thousand`、`million`、`billion`、`and`；空格、逗号、连字符作为分隔符；大小写不敏感。未识别的单词与默认实现一样抛出 `ArgumentException`，异常消息为该单词的小写形式。

## 3. 原有实现的问题

| 实现 | 耗时 | 问题 |
|---|---:|---|
| `EN_To_Arabic_V1` | 约 333 ns | `Replace` / `ToLower` / `Split` 产生 960 B 分配，逐词查字典 |
| `EN_To_Arabic_V2` | 约 176 ns | 消除了分配，但逐词算哈希、查字典，大单位线性查找 |
| `EN_To_Arabic_DeepSeek` | 约 67 ns | 单遍扫描 + `(长度, 首字母)` 查表，但仍然**逐字符**找单词边界 |

也就是说在 DeepSeek 版本之后，剩余的开销主要来自两处：

1. **逐字符扫描**：每个字符都要判断“是不是分隔符”，再判断“单词是不是结束了”。
2. **单词之间的串行依赖**：下一个单词从哪里开始，取决于当前单词的长度；而当前单词的长度要等识别完才知道。于是每个单词都要走完一整条“读字符 → 算哈希 → 取条目 → 取长度 → 读结尾字符 → 前进 → 再读字符”的依赖链。实测这条链约 20 个时钟周期/词，单遍扫描再怎么精简指令也快不过它。

本实现的出发点就是分别解决这两点。

## 4. 核心思路

### 4.1 不逐字符识别单词：一次读 8 个字符

每个单词开头一次性读入 8 个 `char`（两个 64 位块 `q0`、`q1`），并用一条“或”同时完成小写化：

```csharp
ulong q0 = Unsafe.ReadUnaligned<ulong>(ref curB) | GlmEnLower;                      // 第 0..3 个字符
ulong q1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref curB, 8)) | GlmEnLower;    // 第 4..7 个字符
```

其中：

```text
GlmEnLower = 0x0020002000200020
```

对每个 16 位字符做 `| 0x20`，`'A'..'Z'` 变成 `'a'..'z'`，已有的小写字母不变。一个 64 位块只能装 **4** 个 UTF-16 字符，所以 8 个字符需要两块；所有合法单词都不超过 8 个字符，唯一的例外是 9 个字符的 `seventeen`，它单独检查第 9 个字符。

### 4.2 完全哈希：一次乘法加一次移位，直接命中条目

英文数字词只有 33 个，而且前缀高度重复（`four` / `fourteen`、`seven` / `seventeen` / `seventy`……）。本实现不用字典、也不逐个字符比较来区分它们，而是为键集合找一个**完全哈希**：

```text
slot = (key * K) >> s      // K 为 64 位奇数常量，s 取哈希位数
```

对固定的键集合随机搜索 `K`，直到所有键落到互不相同的槽位。两个哈希各自只需要一条 `imul` 和一条 `shr`，没有冲突分支：

| 用途 | 键 | 常量 `K` | 槽位数 |
|---|---|---|---|
| 词族（短字符串路径） | 前 3 个字母 `c0 \| c1<<16 \| c2<<32` | `0x452C582D076BAE9D` | 32（21 个前缀） |
| 单词（SIMD 路径） | 小写化后的 4 字符块 `q0` | `0x250723DBB6D7330D` | 64（33 个键） |

哈希只负责“找到条目”，正确性由随后的掩码比较保证：条目里存着期望的字符 `ExpQ0` / `ExpQ1` 和掩码，不相等就是未识别单词。

```csharp
ulong m = ((q0 ^ e->ExpQ0) & e->MaskQ0) | ((q1 ^ e->ExpQ1) & e->MaskQ1);
if (m != 0) ThrowUnknown(...);
```

### 4.3 分隔符判定全部用 ALU，不查表

```csharp
static bool IsSep(int c) => c == ' ' || (c | 1) == '-';
```

`',' | 1 == '-'`，所以两次比较覆盖三种分隔符。SIMD 路径用的是同一逻辑的向量形式：

```csharp
Vector256.Equals(v, space) | Vector256.Equals(v | one, hyphen)
```

### 4.4 累加规则

与默认实现相同，只有两个状态：

```text
数字词（含 and，值为 0）：current += v
hundred：                 current *= 100
thousand/million/billion：current *= v; total += current; current = 0
结束时：                  total + current
```

## 5. 两条路径

实测发现两种结构各有所长，因此按字符串长度切换，交叉点 `GlmEnShortMaxLen = 28`：

```csharp
return len < GlmEnShortMaxLen ? ConvertShort(s, len) : ConvertLong(s, len);
```

| 路径 | 适用 | 思路 |
|---|---|---|
| `ConvertShort` | 少于 28 个字符 | 单遍扫描，词族表 |
| `ConvertLong` | 28 个字符及以上 | 先用 SIMD 生成“分隔符位图”，再按位图逐词定位 |

### 5.1 短字符串：单遍扫描 + 词族表

短字符串的固定开销比单词间依赖更要紧，所以用最直接的结构：读 8 个字符 → 按前 3 个字母的哈希取词族条目 → 比较 → 根据条目里的长度前进。

词族条目（64 字节）：

| 字段 | 含义 |
|---|---|
| `ExpQ0` / `MaskQ0`、`ExpQ1` / `MaskQ1` | 所有变体共享的前缀 |
| `Val`、`Len`、`Kind` | 短变体的数值、长度、种类；`Len = 0` 表示没有短变体 |
| `LongOff` | 长变体对的偏移；0 表示没有 |

共享前缀的词族由条目指向的“长变体”处理：短变体比较通过后，若紧跟的字符不是分隔符，就再去比较长变体。

| 词族 | 短变体 | 长变体 |
|---|---|---|
| `six` | six（6） | sixteen、sixty |
| `seven` | seven（7） | seventeen、seventy |
| `eight` | eight（8） | eighteen、eighty |
| `nine` | nine（9） | nineteen、ninety |
| `four` | four（4） | fourteen |
| `twe` | 无 | twelve、twenty |
| `thi` | 无 | thirteen、thirty |
| `fift` | 无 | fifteen、fifty |

`seventeen` 是唯一的 9 字母单词，比较时额外检查第 9 个字符是否为 `n`。

词族条目按 **64 字节**对齐（结构体填充到 64 字节）：这样“下标 → 地址”只是一次移位，而不是一次乘法。在 20 个字符左右的输入上这一项约差 2 ns。

### 5.2 长字符串：SIMD 分隔符位图 + 直接表

#### 第一遍：生成位图

```text
位 i（i < n）= 1  ⇔  p[i] 是分隔符
位 i（i ≥ n）= 1        （结尾标记）
```

每个 `Vector256<ushort>` 一次处理 16 个字符，整串只需 `len / 16` 次迭代（基准字符串 84 字符，第一遍只占几个纳秒）。窗口末尾不足 16 个字符的部分不再逐字符处理，而是读窗口**最后 16 个字符**并把掩码移到位；它与前面已处理的部分重叠，按位或是幂等的，所以结果不变。

没有 AVX2 时自动退到 `Vector128`（每次 8 个字符），窗口不足 8 个字符时退到标量循环。三条路径结果完全一致。

#### 64 字符窗口，步进 55

位图放在一个 `ulong` 里，所以以 64 个字符为一个窗口。但单词不能被窗口边界切断，因此约定：**只处理起点在窗口前 55 个字符内的单词**。

- 合法单词最长 9 个字符，起点小于 55 的单词必然完整落在本窗口内；
- 起点在 55 之后的单词留给下一个窗口，窗口每次前进 55；
- 若新窗口开头落在一个单词中间（窗口起点的前一个字符也是单词字符），说明这是上一个窗口已经处理过的单词的尾巴，跳过它。

这样就不需要任何“跨窗口拼接单词”的特殊处理。

#### 第二遍：按位图走，按 (4 字符块, 长度) 直接查表

```csharp
int lead = BitOperations.TrailingZeroCount(~bits);  // 低位连续的 1 = 前导分隔符
bits >>= lead; pos += lead;
int wl = BitOperations.TrailingZeroCount(bits);     // 低位连续的 0 = 单词长度
bits >>= wl; pos += wl;
```

两条 `tzcnt` 就得到下一个单词的起点和长度，完全不读字符串。长度不在 3 ~ 9 之间即为非法单词。

因为**长度在比较之前就已知**，它可以直接并入下标，让每个单词唯一对应一个条目，不再需要任何词族分支：

```text
下标 = slot(q0) * 8 + (wl & 7)       // 长度 3..9 → 3,4,5,6,7,0,1，互不冲突
```

为什么 (前 4 个字符, 长度) 能唯一确定一个单词：

- 共享 4 字符前缀的词族（`four` / `fourteen`、`seve` × 3、`eigh` × 3、`nine` × 3、`thir` × 2、`fift` × 2、`sixt` × 2）长度都不同；
- `twelve` / `twenty` 长度相同，但第 4 个字符不同（`l` / `n`）；
- 3 字母单词（`one`、`two`、`ten`、`six`、`and`）的第 4 个字符就是紧跟的分隔符，所以它们各有 3 个条目，分别对应 `' '`、`','`、`'-'`（终止符 `'\0'` 小写化后也是 `' '`）。

单词条目（32 字节）只有五个字段：`ExpQ0`、`ExpQ1`、`MaskQ1`、`Mult`、`Add`。`Mult == 1` 是数字词，`100` 是 `hundred`，其余是大单位。

这条路线上单词之间没有串行依赖：每个单词的位置由位图决定，与上一个单词的识别结果无关，CPU 可以并行处理相邻的单词。代价是每个单词约 50 条微指令，受前端吞吐量限制，约 13 个时钟周期/词。

#### 字符串末尾的读取

读 8 个字符需要单词后至少还有 4 个字符。单词本身至少 3 个字符，所以第一块 `q0` 总是安全的；第二块 `q1` 需要“剩余不少于 7 个字符”。不满足时不用栈上缓冲区，而是**读字符串的最后 4 个字符**（包含终止符，一定在字符串对象内），再右移对齐：

```csharp
q1 = (read(bend - 3) >> 1) >> ((7 - remaining) * 16 - 1) | GlmEnLower;
```

越界的部分移进来的是 0，小写化后恰好变成 `' '`，正好是“结尾”的语义。拆成 `>> 1` 和 `>> (… - 1)` 两步是为了绕开 C# 对 64 位移位数的掩码（`>> 64` 等于没有移位）。

## 6. 表的存放

三张表放在**同一块非托管内存**里（`NativeMemory.AllocZeroed`，约 19 KB，类型初始化时分配一次，永不移动）：

| 表 | 大小 |
|---|---:|
| 词族表 32 × 64 B | 2 KB |
| 长变体 17 × 40 B | 680 B |
| 单词表 512 × 32 B | 16 KB |

热路径直接用裸指针访问，没有边界检查、没有 `fixed` 带来的 pinned 栈槽、也不经过 GC 静态基。为什么不放在静态字段里见第 9 节。

## 7. 优化过程

下表的数据是基准字符串（84 字符、13 个单词）上的耗时，单位 ns；按长度的对比见 7.1 节。中间数据来自一个临时基准工程：多种实现轮转测量，每轮取多次调用中的最短耗时，再取多轮的最小值。最终结果以 BenchmarkDotNet 为准。

| 阶段 | 主要变化 | 耗时 |
|---|---|---:|
| 初版 | 单遍扫描，词族表（`fixed` 数组），64 KB 分隔符表，`stackalloc` 尾部缓冲区 | 约 93 |
| 去掉固定开销 | 表改到非托管内存；分隔符改 ALU 判定；条目 64 字节步长；尾部不再用缓冲区 | 约 71 ~ 75 |
| SIMD 位图 | 第一遍 SIMD 生成位图，第二遍仍用词族表 | 约 66，但 `one` 从 4.9 ns 变成 9.2 ns |
| 无分支累加 + 直接表 | 去掉词族逻辑，累加全 branchless | 约 75，更慢 |
| 精简位图遍历 | (4 字符块, 长度) 直接表；合并长度检查；尾部向量化；短字符串走标量路径 | 约 55 |
| **最终：混合** | 少于 28 字符走单遍扫描，其余走 SIMD | **约 55**，且短字符串与单遍版持平 |

尝试过但放弃的方案：

| 方案 | 结果 |
|---|---|
| 全 branchless 累加（`current = current * mult + add` 等） | 比 `if (mult == 1)` 分支慢约 7 ns；按分支种类排列后预测器表现并不差 |
| “哈希槽 → 条目指针”间接表 | 多一次 L1 命中，没有收益；改为按步长直接寻址 |
| 用位或 `\|` 合并长度检查 | JIT 生成 9 条 `setcc`，比 `\|\|` 短路分支更慢 |
| 把 `remaining` 比较改成指针比较、下标改成绝对下标等“微优化” | 寄存器压力上升，每个词多出 5 次栈读写，63.7 ns 对 57.7 ns，已回退 |
| `AggressiveOptimization` | 短字符串明显变慢（`one` +40%），长字符串无收益 |
| `stackalloc` 尾部缓冲区 | 强制 rbp 帧、安全 cookie 和 `localloc`，改为“读最后 4 个字符再移位” |
| 用 SWAR（64 位整数模拟）代替 SIMD 生成位图 | 估算每 4 个字符约 18 条指令，远多于 SIMD，没有实现 |

### 7.1 为什么以 28 为交叉点

同一轮临时基准里，两种结构在不同长度下的表现：

| 输入 | 字符数 / 单词数 | DeepSeek | 单遍扫描 | 仅 SIMD | **最终混合** |
|---|---:|---:|---:|---:|---:|
| `one` | 3 / 1 | 4.8 | 4.8 | 6.5 | 5.2 |
| `hundred` | 7 / 1 | 7.2 | 4.8 | 7.5 | 5.2 |
| `one thousand` | 12 / 2 | 12.8 | 8.1 | 11.6 | 9.0 |
| `one hundred and five` | 19 / 4 | 17.9 | 16.8 | 22.1 | 17.7 |
| `one thousand two hundred` | 23 / 4 | 22.9 | 17.0 | 21.2 | 17.2 |
| `two thousand three hundred and five` | 27 / 6 | 31.5 | 29.5 | 27.8 | 27.8 |
| `two thousand three hundred and forty-five` | 36 / 7 | 36.4 | 34.5 | 30.7 | 31.1 |
| 32 个随机的大数 | — | 107.1 | 117.7 | 86.2 | 83.7 |
| 基准字符串 | 84 / 13 | 66.3 | 73.4 | 56.0 | 54.9 |

- 单遍扫描：约 4.8 ns 固定开销 + 每词 3.9 ~ 6.4 ns，受单词间依赖链限制；
- SIMD 路径：约 7.8 ns 固定开销 + 每词 3.3 ~ 3.9 ns，单词越多越划算。

两条线在 27 ~ 36 个字符（6 ~ 7 个单词）之间交叉，取 28。

需要说明的是：对于 `one`、`ninety-nine`、`seventeen` 这类很短的输入，DeepSeek 的实现略快（例如 4.8 ns 对 5.2 ns），因为它不读多余的字符也不算哈希；从 `hundred`、`one thousand` 这样的长度起，本实现开始领先，越长差距越大。

### 7.2 测量上的教训

- 不同轮次之间所有方法都有约 ±10% 的浮动（JIT 分配的代码地址不同带来的对齐 / 分支预测器效应等）。比较时要看**同一轮里相对某个参照实现的比值**，而不是跨运行比较绝对值。
- 临时基准里同一份代码曾出现 55 ~ 64 ns 的波动，而 BenchmarkDotNet 始终稳定在 52 ~ 53 ns；反汇编显示其中一次运行里热循环停留在带插桩 / patchpoint 的中间层编译版本上。以 BenchmarkDotNet 为准。

## 8. 最终基准

测试输入：

```text
seventy-two million, five hundred and forty thousand, three hundred and eighty-eight
```

环境与 [EnglishDeepSeek.md](EnglishDeepSeek.md) 相同：.NET 11、BenchmarkDotNet 0.16.0-preview.2、Release。

| 方法 | 平均耗时 | 每次堆分配 |
|---|---:|---:|
| `EN_To_Arabic_V1` | 333.47 ns | 960 B |
| `EN_To_Arabic_V2` | 176.34 ns | – |
| `EN_To_Arabic_DeepSeek` | 67.36 ns | – |
| **`EN_To_Arabic_Glm`** | **50.74 ns** | **0 B** |

比 `EN_To_Arabic_DeepSeek` 快约 **1.33 倍**，比 `EN_To_Arabic_V2` 快约 **3.5 倍**，比 `EN_To_Arabic_V1` 快约 **6.6 倍**。

同一轮中的中文对照：`CN_To_Arabic` 17.52 ns，`CN_To_Arabic_Glm` 9.68 ns。

最终组合：

```text
每个单词一次读 8 个字符 + 一条“或”小写化
+ 乘法-移位完全哈希直接命中条目 + 掩码比较
+ 少于 28 字符：单遍扫描，词族表（64 字节步长）
+ 其余：SIMD 分隔符位图（64 字符窗口，步进 55）+ (4 字符块, 长度) 直接表
+ 分隔符 ALU 判定，不查表
+ 字符串末尾“读最后 4 个字符再移位”，不用缓冲区
+ 表放非托管内存，裸指针访问
+ 每次调用零分配
```

## 9. .NET 11 下查找表存放位置的坑

这一节记录实现过程中验证到的两个 JIT / 运行时行为，它们决定了表为什么这样存放，也是修正中文 Glm 实现的依据。

### 9.1 大体积静态结构体字段在 GC 堆上，会移动

中文 Glm 实现的表（约 64 KB）最初放在 `static readonly` 的结构体字段里（`fixed` 缓冲区），用 `Unsafe.AsPointer(ref Unsafe.AsRef(in GlmTable))` 取地址。单元测试全部通过，但用对照实验检查这个地址的稳定性时发现了问题：在强制 GC 前后各打印一次地址，

| 静态字段 | 大小 | 强制 GC 前后地址 |
|---|---:|---|
| 小结构体 | 32 B | 不变 |
| 中文查找表结构体 | 约 64 KB（65,680 B） | **变了** |

也就是说在 .NET 11 上，大体积的静态结构体字段并不在静态数据区，而是像数组一样分配在 GC 堆上，并会被压缩式 GC 移动。之前取到的指针从此指向一块已经失效的内存，按它读表只会读到错误的内容。测试没有暴露这个问题，只是因为测试里的 GC 时机碰巧没有落在取地址和使用之间。

解决办法：表放进 `NativeMemory.AllocZeroed` 分配的非托管内存，地址永不移动。英文表约 19 KB，中文表约 64 KB，都只在类型初始化时分配一次，不增加 GC 压力。修正后两个实现都在多轮 `GC.Collect(2, Forced, blocking: true, compacting: true)` 之下保持正确。

### 9.2 `static readonly nint` 会被常量折叠成立即数

把表指针从“静态结构体的地址”改成 `static readonly nint` 之后，中文实现从约 10 ns 退化到约 12 ns。反汇编对比可以看到原因：

- 指针来自一条 `load` 时，JIT 把它提升到寄存器，整个循环只用一个寄存器保存基址；
- 指针是 `readonly` 常量时，JIT 把它折叠成 64 位立即数，认为“立即数是免费的”，于是在**每次循环迭代**里都重新写一遍 `mov r64, imm64`。中文实现的每个字符要重新物化 3 个基址，比用寄存器多出约 3 条指令。

解决办法：中文实现的表指针不加 `readonly`（该字段只在类型初始化时写入一次），JIT 就会按普通静态字段加载并提升到寄存器。`CN_To_Arabic_Glm` 因此从 12.07 ns 回到 **9.68 ns**，与修正前（约 9.7 ~ 10.2 ns）持平或略快。

英文实现的表指针两种写法都测过，BenchmarkDotNet 下没有差别（52.3 ns 对 52.9 ns），保留了 `readonly`。

## 10. 正确性与边界

单元测试：168 个全部通过（Release 与 Debug）。

除此之外，用临时工程把新实现与默认的 `ConvertEnglishToArabic` 逐个比对，要求返回值**和异常**都一致：

- 3,432 个输入：测试套件里的全部用例、全部词汇表单词、大小写与首字母大写、各类分隔符及组合、前导 / 尾随 / 连续分隔符、非法单词、空字符串、300 个随机的大数，以及 3,000 个模糊输入；
- 80,299 个输入，在**优化后的代码**（tier 1）下执行：4 万个随机数字、4 万个模糊输入、28 字符边界两侧的各种长度、跨越多个 64 字符窗口的长字符串、不换行空格、非 ASCII 字符、字符串中间的 `'\0'`、以各种分隔符重复的 `seventeen`；
- 多轮压缩式 GC 之下结果不变；
- 正常路径 `GC.GetAllocatedBytesForCurrentThread()` 增量为 0。

语义上与默认实现保持一致的几个细节：

- 字符串中间的 `'\0'` 不是分隔符，属于单词的一部分，因此包含它的单词无法识别，抛出 `ArgumentException`，与默认实现的 `Split` 行为一致；
- 异常消息是整个单词的小写形式，与默认实现先 `ToLower()` 再抛出一致；
- 非法单词的异常路径会分配消息字符串，这是与默认实现保持一致所必需的；正常路径不分配。

说明：单词识别基于“哈希命中条目后的掩码比较”，掩码只覆盖属于该单词的字符，因此未识别的单词（包括合法单词多了后缀、少了字母、前缀相同的非数字词）都会被正确拒绝。为保持热路径足够短，没有额外校验 9 字符以外的内容——英文数字词本来也不存在这样的合法单词。
