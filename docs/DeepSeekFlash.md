# DeepSeekFlash 中文数字转阿拉伯数字实现技术说明

## 1. 概述

`ChineseToArabicMethod.DeepSeekFlash` 是新增的中文数字转阿拉伯数字实现，目标是在保证正确性的前提下尽可能降低单次转换耗时，并保持每次调用零堆分配。

实现文件：

- `ChineseNumberConvert/NumberConvert.ChineseToArabic.DeepSeekFlash.cs`
- `ChineseNumberConvert/ChineseToArabicMethod.cs`：新增枚举值 `DeepSeekFlash`
- `ChineseNumberConvert/NumberConvert.cs`：接入 `ChineseToArabic` 分发

调用方式：

```csharp
long value = NumberConvert.ChineseToArabic(
    "七千二百五十四万一千三百八十八",
    ChineseToArabicMethod.DeepSeekFlash);

// value == 72541388
```

## 2. 转换模型

算法采用从左到右单遍扫描的“当前段 + 已结算总数”模型，只维护三个状态：

| 状态 | 含义 |
|---|---|
| `total` | 已经由 `万` / `亿` 结算完成的数值 |
| `section` | 当前 `万` / `亿` 段内，由 `十` / `百` / `千` 累计出的值 |
| `digit` | 最近遇到的一个数字；`0` 表示没有有效数字或刚遇到 `零` |

查找表将字符转换成整数 `v` 后，按以下规则更新状态：

| 字符类别 | 表值 `v` | 状态变化 |
|---|---:|---|
| `零` ～ `九` | 0 ～ 9 | `digit = v` |
| `十` | 10 | `section += max(digit, 1) * 10`，`digit = 0` |
| `百` | 100 | `section += max(digit, 1) * 100`，`digit = 0` |
| `千` | 1000 | `section += max(digit, 1) * 1000`，`digit = 0` |
| `万` | 10000 | `total += (section + digit) * 10000`，`section = digit = 0` |
| `亿` | 100000000 | `total = (total + section + digit) * 100000000`，`section = digit = 0` |

扫描结束后返回：

```csharp
total + section + digit
```

### 2.1 关键语义

- `十` / `百` / `千` 前没有数字时按 `1` 处理，因此 `十` = 10、`十五` = 15。代码中通过 `digit == 0 ? 1 : digit` 实现，等价于 `max(digit, 1)`。
- `零` 映射为 0，只承担占位和清理 `digit` 的作用，不产生额外数值。
- `万` 把当前段结算进 `total`。
- `亿` 使用 `total = (total + ...) * 亿`，而不是简单累加，因此支持 `一万亿`、`一亿亿` 这类大单位嵌套。若只用 `total += ...`，`一万亿` 会丢失前面的 `万`。

### 2.2 示例推演

输入：`一亿零二十万六千七百八十九`

| 扫描到 | 状态变化 |
|---|---|
| `一` | `digit = 1` |
| `亿` | `total = (0 + 0 + 1) * 100000000 = 100000000` |
| `零` | `digit = 0` |
| `二` | `digit = 2` |
| `十` | `section = 2 * 10 = 20`，`digit = 0` |
| `万` | `total += (20 + 0) * 10000 = 100200000` |
| `六千七百八十九` | `section = 6789` |
| 结束 | 返回 `100200000 + 6789 = 100206789` |

## 3. 查找表设计

### 3.1 按字符低字节索引

15 个中文数字字符的 UTF-16 低字节互不相同：

| 字符 | 低字节 | 字符 | 低字节 |
|---|---:|---|---:|
| 一 | 0x00 | 十 | 0x41 |
| 七 | 0x03 | 千 | 0x43 |
| 万 | 0x07 | 九 | 0x5D |
| 三 | 0x09 | 八 | 0x6B |
| 六 | 0x6D | 百 | 0x7E |
| 二 | 0x8C | 五 | 0x94 |
| 亿 | 0xBF | 四 | 0xDB |
| 零 | 0xF6 |  |  |

因此使用一张按字符低字节索引的 256 项 `int` 查找表即可完成映射：

```csharp
private static readonly int[] DeepSeekFlashTable = CreateDeepSeekFlashTable();
```

相比 `switch` 或 `Dictionary<char, int>`：

- 一次数组索引即可得到表值，无需多次比较或哈希；
- 256 项 `int` 只占 1 KB；
- 查找表常驻 L1 缓存，访问延迟低。

### 3.2 表项直接存数值

表项直接存储实际数值：

- 数字：0 ～ 9；
- 单位：10、100、1000、10000、100000000；
- 未使用槽位：`DeepSeekFlashInvalid = 1001`。

`1001` 不会命中 `<= 9`、`<= 1000`、`== 10000`、`== 100000000` 中的任何分支，因此处理时会自动忽略。这样处理字符时不需要二次查表，也不需要额外的单位换算。

### 3.3 静态内存对比

现有的部分实现使用 `int[char.MaxValue]` 映射表，每个约 256 KB，两张合计约 512 KB。新实现只使用一个 256 项 `int` 表（约 1 KB），且实现位于 `NumberConvert` 分部类中，首次仅调用新方法时不会触发 `ChineseToArabicImpl` 的静态构造，不会初始化那两张约 512 KB 的静态表。

## 4. 热路径优化

### 4.1 单遍扫描

算法只从左到右扫描一次，时间复杂度为 `O(n)`：

- 不回溯；
- 不拆分字符串；
- 不生成中间字符串或集合；
- 不创建临时数组。

### 4.2 4 倍循环展开

主循环每次处理 4 个字符：

```csharp
for (; i + 4 <= len; i += 4)
{
    DeepSeekFlashProcess(Unsafe.Add(ref table, cur & 0xFF), ref total, ref section, ref digit);
    // 其余 3 个位置同理
    cur = ref Unsafe.Add(ref cur, 4);
}
```

目的：

- 减少循环计数、条件判断和跳转次数；
- 展开后的每个位置拥有独立的指令位置和分支预测历史，对常见“数字—单位”交替模式更友好；
- 在典型 15 字符输入上，主循环执行三次 4 字符块，剩余 3 个字符按 2 / 1 阶梯处理。

尾部处理：

```csharp
if (i + 2 <= len) { /* 处理 2 个字符 */ }
if (i < len)      { /* 处理 1 个字符 */ }
```

这样尾部不再进入逐字符循环，也避免了 `switch` 或跳转表的额外分支。

### 4.3 内联与寄存器状态

`DeepSeekFlashProcess` 标有 `AggressiveInlining`。`total`、`section`、`digit` 通过 `ref` 传入，JIT 内联后会把这些状态提升到寄存器中，避免每次字符处理的函数调用和内存读写。

公开方法 `ConvertChineseToArabic_DeepSeekFlash` 标有 `AggressiveInlining`。在 .NET 11 上做过如下对比：

- 8 倍展开 + `AggressiveInlining`：方法体积过大，内联进 `ChineseToArabic` 的 `switch` 分发方法后导致分发方法代码膨胀，公开 API 耗时约 16 ns；
- 8 倍展开 + `NoInlining`：避免分发方法膨胀后恢复到约 9.2 ns；
- 4 倍展开 + `AggressiveInlining`：既能让 JIT 将方法内联进分发方法，又保持代码规模较小，公开 API 约 6.24 ns，为最优组合。

### 4.4 消除边界检查

```csharp
ref int table = ref MemoryMarshal.GetArrayDataReference(DeepSeekFlashTable);
ref char cur = ref MemoryMarshal.GetReference(chineseNumber.AsSpan());
```

之后使用 `Unsafe.Add` 访问表项和字符：

- 不生成数组边界检查；
- 不产生 `Span` 切片额外开销；
- `ref char` 指向字符串内部，配合 `Unsafe.Add` 顺序推进；
- 尾部只处理字符串范围内的字符，不依赖字符串结尾的 `\0` 终止符。

### 4.5 分支顺序

按字符出现频率安排判断顺序：

1. 数字：`v <= 9`
2. 小单位：`v <= 1000`
3. `万`：`v == 10000`
4. `亿`：`v == 100000000`

数字通常占输入字符的一半左右，放在最前面；小单位次之；`万` / `亿` 出现频率最低。

### 4.6 零分配

每次调用过程中：

- 不创建 `StringBuilder`；
- 不创建数组；
- 不创建集合；
- 不装箱；
- 不抛出异常（正常合法输入）；
- 不产生字符串切片。

BenchmarkDotNet 的 `MemoryDiagnoser` 显示每次调用分配为 **0 B**。

## 5. 正确性与边界

- 空字符串返回 0；
- `零` 返回 0；
- 正确处理 `十`、`十五`、`一百零八` 等前导单位和零占位；
- 支持 `万` / `亿` 嵌套：`一万亿`、`一亿亿` 等；
- 尾部 1 ～ 3 个字符按 2 / 1 阶梯处理，不会越界读取；
- `DeepSeekFlash` 相关测试通过，并额外验证了 1 ～ 200000 的数字转中文再转回。

输入假设与其他实现一致：输入是标准中文数字字符。查找表按低字节索引，15 个标准数字字符都能唯一映射；为保持热路径足够短，未增加额外的非法字符校验指令。

## 6. 方案取舍

开发过程中实际比较过多种实现方式：

| 方案 | 实测表现 | 结论 |
|---|---:|---|
| 256 项 `int[]` 表 + 4 倍展开 + 2/1 尾段 + `AggressiveInlining` | 最快 | 最终采用 |
| 8 倍展开 + `AggressiveInlining` | 分发方法膨胀，约 16 ns | 放弃 |
| 8 倍展开 + `NoInlining` | 约 9.2 ns | 放弃 |
| 1024 项表（用低 10 位避免 `\0` 与 `一` 冲突） | 更慢 | 放弃 |
| 读取字符串末尾 `\0` 的越界尾部处理 | 需要更大表或额外哈希，反而更慢 | 放弃 |
| 固定缓冲区指针表 | 比数组数据引用慢 | 放弃 |
| 16 倍展开 + `switch` 尾段 | 与 8 倍展开接近，未带来收益 | 放弃 |
| 专门处理“数字 + 单位”配对 | 分支更多，明显更慢 | 放弃 |
| 完美哈希 + 常量位表 | 额外乘法和位移明显更慢 | 放弃 |

最终组合：**256 项 `int[]` 表 + 4 倍展开主循环 + 2 / 1 尾段 + `ref` 游标 + `Unsafe.Add` + `AggressiveInlining`**。

## 7. 基准测试

测试输入：

```text
七千二百五十四万一千三百八十八
```

环境：.NET 11，BenchmarkDotNet 0.16.0-preview.2，Release，调用公开的 `NumberConvert.ChineseToArabic` API；CPU 为 Intel Core i7-11700K，Windows 11。

| 方法 | 平均耗时 | 每次堆分配 |
|---|---:|---:|
| **DeepSeekFlash** | **6.24 ns** | **0 B** |
| Glm | 8.10 ns | 0 B |
| Default | 15.09 ns | 0 B |
| Claude | 15.11 ns | 0 B |

结论：

- `DeepSeekFlash` 比 Glm 快约 **23%**（6.24 ns 对 8.10 ns），比 Default 快约 **2.4 倍**；
- 所有实现每次调用均为 **0 B** 分配。

## 8. 测试覆盖

- 原有测试用例全部保留，并加入了 `DeepSeekFlash` 的断言；
- 新增边界用例：
  - 空字符串；
  - `一万亿`；
  - `一亿亿`；
- 另外验证了 1 ～ 200000 的数字转中文再转回的结果正确性。

## 9. 目标框架与依赖

- 主项目和测试项目的目标框架均为 `net11.0`；
- `LangVersion` 为 `latest`；
- 使用 `BenchmarkDotNet 0.16.0-preview.2`，以支持 .NET 11 运行时。
