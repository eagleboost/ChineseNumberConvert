namespace ChineseNumberConvert;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static partial class NumberConvert
{
  // 以字符低字节为下标：15 个中文字符的低字节互不相同，因此 256 项的 int 表即可完成查表。
  // 表项直接编码数值：数字 0..9、单位 10/100/1000/10000/100000000；
  // 其余槽位取一个不会命中任何分支的值，处理时自动忽略。
  private const int DeepSeekFlashInvalid = 1001;
  private static readonly int[] DeepSeekFlashTable = CreateDeepSeekFlashTable();

  private static int[] CreateDeepSeekFlashTable()
  {
    var table = new int[256];
    Array.Fill(table, DeepSeekFlashInvalid);
    table['零' & 0xFF] = 0;
    table['一' & 0xFF] = 1;
    table['二' & 0xFF] = 2;
    table['三' & 0xFF] = 3;
    table['四' & 0xFF] = 4;
    table['五' & 0xFF] = 5;
    table['六' & 0xFF] = 6;
    table['七' & 0xFF] = 7;
    table['八' & 0xFF] = 8;
    table['九' & 0xFF] = 9;
    table['十' & 0xFF] = 10;
    table['百' & 0xFF] = 100;
    table['千' & 0xFF] = 1000;
    table['万' & 0xFF] = 10000;
    table['亿' & 0xFF] = 100000000;
    return table;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void DeepSeekFlashProcess(int v, ref long total, ref long section, ref int digit)
  {
    if (v <= 9)
    {
      digit = v;
    }
    else if (v <= 1000)
    {
      section += (digit == 0 ? 1 : digit) * v;
      digit = 0;
    }
    else if (v == 10000)
    {
      total += (section + digit) * 10000L;
      section = 0;
      digit = 0;
    }
    else if (v == 100000000)
    {
      total = (total + section + digit) * 100000000L;
      section = 0;
      digit = 0;
    }
  }

  /// <summary>
  /// 中文数字 → 阿拉伯数字：单遍从左到右扫描，零堆分配。
  /// 256 项查找表按字符低字节索引，全部状态保存在寄存器中；循环 8 倍展开以摊薄控制开销，
  /// 尾部按 4/2/1 阶梯处理；用 ref 游标遍历字符串，避免逐字符边界检查。
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static long ConvertChineseToArabic_DeepSeekFlash(string chineseNumber)
  {
    int len = chineseNumber.Length;
    if (len == 0)
    {
      return 0;
    }

    ref int table = ref MemoryMarshal.GetArrayDataReference(DeepSeekFlashTable);
    long total = 0;
    long section = 0;
    int digit = 0;
    ref char cur = ref MemoryMarshal.GetReference(chineseNumber.AsSpan());
    int i = 0;

    for (; i + 8 <= len; i += 8)
    {
      DeepSeekFlashProcess(Unsafe.Add(ref table, cur & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 1) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 2) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 3) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 4) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 5) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 6) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 7) & 0xFF), ref total, ref section, ref digit);
      cur = ref Unsafe.Add(ref cur, 8);
    }

    if (i + 4 <= len)
    {
      DeepSeekFlashProcess(Unsafe.Add(ref table, cur & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 1) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 2) & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 3) & 0xFF), ref total, ref section, ref digit);
      cur = ref Unsafe.Add(ref cur, 4);
      i += 4;
    }

    if (i + 2 <= len)
    {
      DeepSeekFlashProcess(Unsafe.Add(ref table, cur & 0xFF), ref total, ref section, ref digit);
      DeepSeekFlashProcess(Unsafe.Add(ref table, Unsafe.Add(ref cur, 1) & 0xFF), ref total, ref section, ref digit);
      cur = ref Unsafe.Add(ref cur, 2);
      i += 2;
    }

    if (i < len)
    {
      DeepSeekFlashProcess(Unsafe.Add(ref table, cur & 0xFF), ref total, ref section, ref digit);
    }

    return total + section + digit;
  }
}
