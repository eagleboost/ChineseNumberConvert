namespace ChineseNumberConvert;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static partial class NumberConvert
{
  public static partial class ChineseToArabicImpl
  {
    // ===== 算法 =====
    // 从左到右单遍扫描，只需三个寄存器状态：
    //   数字        → num = d（零 = 0）
    //   十/百/千    → section += (num == 0 ? 1 : num) × 单位，num = 0（"十五"按"一十五"）
    //   万/亿       → total += (section + num) × 单位，section = num = 0（结算当前段）
    //   其它字符    → 忽略；结束时返回 total + section + num
    //
    // ===== 性能要点 =====
    // 1. 查找表全部放在一块非托管内存里：地址永不移动、不经 GC、无需 pin，取基址只需一条 load。
    // 2. 字符串用 ref 游标遍历：GC 可跟踪、无需 pin（fixed 会强制产生 pinned 栈槽）。
    // 3. 两倍展开 + 借助字符串结尾的 '\0'（类别码为"未知"，会被忽略）省掉奇数长度的尾部分支。
    // 4. 类别码/数字用 long，避免 32→64 位索引的零扩展指令；"缺省数字视为一"同样查表。
    private const int GlmKindCount = 65536;  // 覆盖全部 char，任意字符可直接作下标
    private const int GlmUnitCount = 16;
    private const int GlmDigitOrOneOffset = GlmKindCount + GlmUnitCount * sizeof(long);

    // 类别码（由 Kind 表查得）
    private const byte GlmUnknown = 10;    // 未识别字符（含 '\0'）：忽略
    private const byte GlmWan = 14;        // 11..13 = 十/百/千；14/15 = 万/亿

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct GlmTables
    {
      public fixed byte Kind[GlmKindCount];       // char → 类别码
      public fixed long Unit[GlmUnitCount];       // 类别码 → 单位值
      public fixed byte DigitOrOne[16];           // num → (num == 0 ? 1 : num)
    }

    // 表放在非托管内存里：地址永不移动，热路径可以放心使用裸指针。
    //（.NET 11 上 64KB 级别的静态结构体字段实际分配在 GC 堆上并会被 GC 移动，
    //  用 Unsafe.AsPointer 取到的地址跨 GC 后会失效，所以不能把表放在静态字段里。）
    // 故意不加 readonly：readonly 的 nint 会被 JIT 常量折叠成 64 位立即数，在循环里每次都重新物化；
    // 普通静态字段则会被提升到寄存器，只读一次。该字段只在类型初始化时写入一次。
    private static nint GlmTablesPtr = CreateGlmTables();

    private static unsafe nint CreateGlmTables()
    {
      var t = (GlmTables*)NativeMemory.AllocZeroed((nuint)sizeof(GlmTables));
      byte* kind = t->Kind;
      new Span<byte>(kind, GlmKindCount).Fill(GlmUnknown);
      kind['零'] = 0;
      kind['一'] = 1;
      kind['二'] = 2;
      kind['三'] = 3;
      kind['四'] = 4;
      kind['五'] = 5;
      kind['六'] = 6;
      kind['七'] = 7;
      kind['八'] = 8;
      kind['九'] = 9;
      kind['十'] = 11;
      kind['百'] = 12;
      kind['千'] = 13;
      kind['万'] = GlmWan;
      kind['亿'] = 15;

      long* unit = t->Unit;
      unit[11] = 10;
      unit[12] = 100;
      unit[13] = 1000;
      unit[14] = 10_000;
      unit[15] = 100_000_000;

      byte* digitOrOne = t->DigitOrOne;
      digitOrOne[0] = 1;
      for (int i = 1; i < 10; i++) digitOrOne[i] = (byte)i;
      return (nint)t;
    }

    private static unsafe byte* GlmKindPtr => (byte*)GlmTablesPtr;

    /// <summary>
    /// 中文数字 → 阿拉伯数字（GLM 实现）：单次从左到右扫描，全部状态在寄存器中，零堆分配。
    /// 内联后 JIT 可把表指针等循环不变量提升到调用方的循环之外，因此请求积极内联。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe long ConvertChineseToArabic_Glm(string chineseNumber)
    {
      int len = chineseNumber.Length;
      if (len == 0) return 0;

      long total = 0;     // 已结算的 万/亿 段
      long section = 0;   // 当前段内的 千/百/十 累计
      long num = 0;       // 最近一个数字（零=0；单位之后复位为 0）

      byte* kind = GlmKindPtr;
      long* unit = (long*)(kind + GlmKindCount);
      byte* digitOrOne = kind + GlmDigitOrOneOffset;

      ref char cur = ref MemoryMarshal.GetReference(chineseNumber.AsSpan());
      // .NET 字符串总是以 '\0' 结尾，而 '\0' 的类别码是"未知"（会被忽略），
      // 所以奇数长度时多读一个字符是安全的 —— 这样就无需处理尾部单个字符的分支。
      int pairs = (len + 1) >> 1;
      do
      {
        // 两倍展开：偶数位几乎总是数字、奇数位几乎总是单位，
        // 两份分支各自拥有独立的分支预测器条目，预测更稳定；同时减少循环控制开销。
        Process(ref cur, kind, unit, digitOrOne, ref total, ref section, ref num);
        Process(ref Unsafe.Add(ref cur, 1), kind, unit, digitOrOne, ref total, ref section, ref num);
        cur = ref Unsafe.Add(ref cur, 2);
      } while (--pairs != 0);

      return total + section + num;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Process(ref char cur, byte* kind, long* unit, byte* digitOrOne,
      ref long total, ref long section, ref long num)
    {
      long k = kind[(uint)cur];
      if (k < 10)
      {
        // 零一二三四五六七八九
        num = k;
      }
      else if (k > GlmUnknown)
      {
        if (k < GlmWan)
        {
          // 十/百/千：前面没有数字（如"十五"）时按"一"计
          section += digitOrOne[num] * unit[k];
          num = 0;
        }
        else
        {
          // 万/亿：结算当前段
          total += (section + num) * unit[k];
          section = 0;
          num = 0;
        }
      }
      // 其它字符忽略
    }
  }
}
