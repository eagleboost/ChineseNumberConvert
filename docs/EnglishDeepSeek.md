# EN_To_Arabic_DeepSeek 优化思路

## 1. 接口

方法路径：

```text
ChineseNumberConvert.NumberConvert.EnglishToArabicImpl.ConvertEnglishToArabic_DeepSeek
```

调用示例：

```csharp
long value = NumberConvert.EnglishToArabicImpl.ConvertEnglishToArabic_DeepSeek(
    "seventy-two million, five hundred and forty thousand, three hundred and eighty-eight");

// value == 72541388
```

实现文件：

- `ChineseNumberConvert/NumberConvert.EnglishToArabic.DeepSeek.cs`
- `ChineseNumberConvert/NumberConvert.EnglishToArabic.cs` 中的 `EnglishToArabicImpl` 改为 `partial`
- `ChineseNumberConvert/Benchmark.cs` 新增 `EN_To_Arabic_DeepSeek`
- `ChineseNumberConvert.Tests/EnglishNumberTests.cs` 新增对应测试

## 2. 目标

要求：

- 支持英文数字转阿拉伯数字
- 尽可能快
- 每次调用零堆分配
- 不改变原有英文数字转换方法的语义

支持范围与现有英文实现一致：

- `zero` ~ `nineteen`
- `twenty` ~ `ninety`
- `hundred`
- `thousand`
- `million`
- `billion`
- `and`
- 空格、逗号、连字符作为分隔符
- 大小写混合输入

未支持的词（如 `trillion`）与现有实现保持一致，抛出 `ArgumentException`。

## 3. 原有实现的问题

原有 `EN_To_Arabic_V1`：

```csharp
englishNumber = englishNumber.Replace("-", " ").ToLower();
var words = englishNumber.Split(new[] { ' ', '-', ',' }, StringSplitOptions.RemoveEmptyEntries);
```

它的问题：

- `Replace` 产生新字符串
- `ToLower` 产生新字符串
- `Split` 产生数组和子字符串
- 每个单词做 `Dictionary<string, long>` 查找
- 每次调用约 960 B 分配

原有 `EN_To_Arabic_V2` 使用 `ReadOnlySpan<char>` 消除了分配，但仍然：

- 对每个单词计算字符哈希
- 使用字典查找
- 对大型单位做数组线性查找
- 大量重复 `GetCharHash(word)` 调用

因此在 `.NET 11` 下仍有约 176 ns 的耗时。

## 4. 核心思路

### 4.1 完全基于 Span 扫描

新实现不创建任何中间字符串、数组或集合：

```csharp
var span = englishNumber.AsSpan();
```

直接在原始字符串的 `ReadOnlySpan<char>` 上切分单词。

### 4.2 单词识别：查表代替 Dictionary

英文数字词数量有限，而且词形可以用以下信息快速区分：

- 单词长度
- 首字母
- 必要时再检查第二、第三个字符

因此构造一张 320 项的 `int` 表：

```csharp
private static readonly int[] WordValueTable = CreateWordValueTable();
```

下标：

```csharp
(length << 5) | (AsciiLower(word[0]) & 31)
```

表项含义：

| 表项 | 含义 |
|---:|---|
| `>= 0` | 直接得到数值 |
| `-1` | 未识别 |
| `-2` ~ `-9` | 同前缀的歧义组，需要继续检查后续字符 |

这张表只占约 **1.25 KB**，避免使用字典和字符串哈希。

### 4.3 歧义组处理

部分英文数字词长度相同、首字母相同：

| 词 | 歧义组 | 区分方式 |
|---|---|---|
| two / ten | 长度 3，首字母 t | 看第二个字符 w / e |
| four / five | 长度 4，首字母 f | 看第二个字符 o / i |
| forty / fifty | 长度 5，首字母 f | 看第二个字符 o / i |
| seven / sixty | 长度 5，首字母 s | 看第二个字符 e / i |
| eleven / eighty | 长度 6，首字母 e | 看第二个字符 l / i |
| twelve / twenty / thirty | 长度 6，首字母 t | thirty 看 h，twelve/twenty 看第四个字符 l / n |
| sixteen / seventy | 长度 7，首字母 s | 看第二个字符 i / e |
| thirteen / thousand | 长度 8，首字母 t | 看第三个字符 i / o |

这样大多数单词只需要一次查表，只有少数歧义词需要额外判断。

### 4.4 大小写不敏感

英文输入可能存在首字母大写的情况，例如：

```text
Seventy-two million
```

新实现不使用 `ToLower()`，而是对 ASCII 字母做位运算：

```csharp
private static char AsciiLower(char c)
{
    return (char)(c | 0x20);
}
```

这样不需要申请新字符串，也不会受文化区域设置影响。

### 4.5 分隔符处理

空格、逗号、连字符都视为分隔符。实现中会合并跳过连续的分隔符，例如：

```text
seventy-two  million, five hundred
```

不会因为连续空格、逗号加空格等情况产生空单词。

### 4.6 当前段与累计结果

解析状态只有两个数值：

- `currentValue`：当前 `thousand` / `million` / `billion` 段内的累计值
- `result`：已经结算的大单位累计结果

规则：

```text
小于 100 的词：currentValue += value
hundred：     currentValue *= 100
大单位：      currentValue *= value
              result += currentValue
              currentValue = 0
结束时：      result + currentValue
```

示例：`seventy-two million, five hundred and forty thousand, three hundred and eighty-eight`

```text
seventy   -> current = 70
two       -> current = 72
million   -> result = 72000000, current = 0
five      -> current = 5
hundred   -> current = 500
and       -> 忽略
forty     -> current = 540
thousand  -> result += 540 * 1000 = 72540000, current = 0
three     -> current = 3
hundred   -> current = 300
and       -> 忽略
eighty    -> current = 380
eight     -> current = 388
结果       -> 72541388
```

## 5. 热路径优化细节

### 5.1 查找表引用提升

在循环中每次通过静态字段访问表，会重复加载静态字段。实现中提前取出表引用：

```csharp
ref int table = ref MemoryMarshal.GetArrayDataReference(WordValueTable);
```

之后使用：

```csharp
Unsafe.Add(ref table, index)
```

这样做有两个效果：

- 避免每次单词查表都重新加载静态字段
- 不需要数组边界检查

### 5.2 辅助方法内联

以下方法使用 `AggressiveInlining`：

- `AsciiLower`
- `GetEnglishWordValue`
- `ApplyWordValue`

而公开方法 `ConvertEnglishToArabic_DeepSeek` **没有**标记 `AggressiveInlining`。

实测发现，公开方法包含主循环和大量分支，标记 `AggressiveInlining` 后反而会改变 JIT 的代码生成，性能从约 71 ns 退化到约 80 ns；移除该标记后耗时恢复到约 71 ns。

### 5.3 合并分隔符跳过

最开始，处理一个逗号加空格需要主循环执行两次：

1. 主循环看到逗号，跳过
2. 主循环看到空格，再次跳过

后来改为在内层循环中连续跳过所有分隔符，减少循环条件和分支次数。

### 5.4 避免 ToLower / Replace / Split / Dictionary

每一次调用中不产生：

- 新的字符串
- 单词数组
- 子字符串
- 字典查找

因此：

```text
Allocated = 0 B
```

## 6. 优化过程

实现过程中实际比较过的方案：

| 阶段 | 主要变化 | 实测 |
|---|---|---:|
| 初始实现 | 按长度 + 首字母 switch 分类，公开方法 `AggressiveInlining` | 约 83.9 ns |
| 查表优化 | 使用 `(长度, 首字母)` 查表 + `ApplyWordValue` 辅助方法 | 约 79.9 ns |
| 内联调整 | 去掉公开方法的 `AggressiveInlining` | 约 71.5 ns |
| 分隔符合并 | 内层循环连续跳过空格、逗号、连字符 | 约 70.9 ns |
| 查找表引用提升 | `GetArrayDataReference` + `Unsafe.Add` | 约 67.6 ns |
| 最终完整基准 | 原基准下 V1 / V2 / 新实现对比 | 约 68 ~ 70 ns |

尝试过但放弃的方案：

| 方案 | 结果 |
|---|---|
| 用 `(长度, 首字母, 第二个字母)` 的 40 KB 大表 | 约 70.7 ns，相比小表没有明显收益，静态内存却增加 30 多倍 |
| 用字母范围判断分隔符 | 约 83 ~ 92 ns，比直接判断空格/逗号/连字符更慢 |
| 用 `ref char` 游标访问字符 | 约 70.6 ns，比 Span 索引慢 |
| 把 Span 长度提前缓存到局部变量 | 约 76.2 ns，反而变慢 |
| 让公开方法内联 | 约 80 ns，比不内联慢 |

最终采用的组合：

```text
ReadOnlySpan<char> 扫描
+ (长度, 首字母) 查表
+ 歧义组按后续字符判断
+ 合并分隔符跳过
+ 查找表引用提升
+ 辅助方法 AggressiveInlining
+ 每次调用零分配
```

## 7. 最终基准

测试输入：

```text
seventy-two million, five hundred and forty thousand, three hundred and eighty-eight
```

环境：`.NET 11`、BenchmarkDotNet 0.16.0-preview.2、Release、Intel Core i7-11700K。

| 方法 | 平均耗时 | 每次堆分配 |
|---|---:|---:|
| `EN_To_Arabic_V1` | 343.47 ns | 960 B |
| `EN_To_Arabic_V2` | 176.02 ns | 0 B |
| **`EN_To_Arabic_DeepSeek`** | **约 68 ~ 70 ns** | **0 B** |

与 `EN_To_Arabic_V1` 相比约快 **5 倍**，与 `EN_To_Arabic_V2` 相比约快 **2.6 倍**。

## 8. 与中文实现的比较

同一轮基准测试中的对照：

| 方法 | 输入长度 | 平均耗时 | 每字符耗时 | 每次分配 |
|---|---:|---:|---:|---:|
| `CN_To_Arabic_DeepSeekFlash` | 15 字符 | 5.71 ns | 约 0.38 ns/字符 | 0 B |
| `EN_To_Arabic_DeepSeek` | 84 字符 | 68.03 ns | 约 0.81 ns/字符 | 0 B |

结论：

- 中文字符数约为英文的 1/5.6
- 单字符处理成本中文约为英文的 1/2.1
- 两个因素共同导致中文总耗时约为英文的 1/12

英文实现虽然已经做到零分配和查表识别，但仍然需要：

- 识别单词边界
- 根据长度和前缀区分英文数字词
- 处理 `and`、`hundred`、`thousand` 等语法词
- 区分 `seven` / `seventy`、`thirteen` / `thousand` 等前缀相近的词

所以英文数字转换仍然比中文数字转换复杂。这一点与“中英文效率比较的一个侧面”这篇文章的结论一致，但文章中的“英文转换必然产生内存分配”只适用于早期的 `Replace` / `Split` / 字典实现，新的英文实现同样可以做到零分配。

## 9. 正确性与边界

已验证：

- 所有 0 ~ 19 的英文数字词
- 所有整十数
- `hundred`、`thousand`、`million`、`billion`
- `and` 被忽略
- `zero` 返回 0
- 多个连续空格
- 逗号、连字符、空格组合
- 大小写混合
- 空字符串返回 0

测试结果：

```text
通过: 146，失败: 0，总计: 146
```

说明：单词识别主要通过长度和必要的前缀字符判断，优先保证合法英文数字输入的性能，不额外校验非法单词的全部字符。遇到无法识别的单词时抛出 `ArgumentException`。
