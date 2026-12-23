namespace ChineseNumberConvert;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static partial class NumberConvert
{
  public static partial class EnglishToArabicImpl
  {
    // 用 (单词长度, 首字母) 作为下标；值 >= 0 表示已确定的数值，
    // -1 表示未知，-2..-9 表示需要继续看后续字符才能区分的歧义组。
    private static readonly int[] WordValueTable = CreateWordValueTable();

    private static int[] CreateWordValueTable()
    {
      var table = new int[10 * 32];
      Array.Fill(table, -1);

      Set(table, 3, 'a', 0);    // and
      Set(table, 3, 'o', 1);    // one
      Set(table, 3, 's', 6);    // six
      Set(table, 3, 't', -2);   // two / ten
      Set(table, 4, 'z', 0);    // zero
      Set(table, 4, 'f', -3);   // four / five
      Set(table, 4, 'n', 9);    // nine
      Set(table, 5, 't', 3);    // three
      Set(table, 5, 'e', 8);    // eight
      Set(table, 5, 'f', -4);   // forty / fifty
      Set(table, 5, 's', -5);   // seven / sixty
      Set(table, 6, 'e', -6);   // eleven / eighty
      Set(table, 6, 'n', 90);   // ninety
      Set(table, 6, 't', -7);   // twelve / twenty / thirty
      Set(table, 7, 'f', 15);   // fifteen
      Set(table, 7, 's', -8);   // sixteen / seventy
      Set(table, 7, 'h', 100);  // hundred
      Set(table, 7, 'm', 1_000_000);      // million
      Set(table, 7, 'b', 1_000_000_000);  // billion
      Set(table, 8, 't', -9);   // thirteen / thousand
      Set(table, 8, 'f', 14);   // fourteen
      Set(table, 8, 'e', 18);   // eighteen
      Set(table, 8, 'n', 19);   // nineteen
      Set(table, 9, 's', 17);   // seventeen

      return table;
    }

    private static void Set(int[] table, int length, char firstChar, int value)
    {
      table[(length << 5) | (firstChar & 31)] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char AsciiLower(char c)
    {
      return (char)(c | 0x20);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEnglishWordValue(ReadOnlySpan<char> word, ref int table)
    {
      int length = word.Length;
      if ((uint)(length - 3) > 6)
      {
        return -1;
      }

      int value = Unsafe.Add(ref table, (length << 5) | (AsciiLower(word[0]) & 31));
      if (value >= 0)
      {
        return value;
      }

      switch (value)
      {
        case -2: return AsciiLower(word[1]) == 'w' ? 2 : 10;        // two / ten
        case -3: return AsciiLower(word[1]) == 'o' ? 4 : 5;         // four / five
        case -4: return AsciiLower(word[1]) == 'o' ? 40 : 50;       // forty / fifty
        case -5: return AsciiLower(word[1]) == 'e' ? 7 : 60;        // seven / sixty
        case -6: return AsciiLower(word[1]) == 'l' ? 11 : 80;       // eleven / eighty
        case -7:
          if (AsciiLower(word[1]) == 'h')
          {
            return 30;                                              // thirty
          }
          return AsciiLower(word[3]) == 'l' ? 12 : 20;              // twelve / twenty
        case -8: return AsciiLower(word[1]) == 'i' ? 16 : 70;       // sixteen / seventy
        case -9:
          if (AsciiLower(word[1]) == 'h')
          {
            return AsciiLower(word[2]) == 'i' ? 13 : 1000;          // thirteen / thousand
          }
          return -1;
        default: return -1;
      }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyWordValue(int value, ref long result, ref long currentValue)
    {
      if (value < 100)
      {
        currentValue += value;
      }
      else if (value == 100)
      {
        currentValue *= 100;
      }
      else
      {
        currentValue *= value;
        result += currentValue;
        currentValue = 0;
      }
    }

    /// <summary>
    /// 英文数字 → 阿拉伯数字：单遍扫描，零堆分配。
    /// 直接在字符串 Span 上切分单词，用 (长度, 首字母) 查表识别数字词，
    /// 避免 Replace / Split / ToLower / Dictionary 带来的字符串分配。
    /// </summary>
    public static long ConvertEnglishToArabic_DeepSeek(string englishNumber)
    {
      var span = englishNumber.AsSpan();
      ref int table = ref MemoryMarshal.GetArrayDataReference(WordValueTable);
      long result = 0;
      long currentValue = 0;
      int i = 0;

      while (i < span.Length)
      {
        char c;
        while (i < span.Length)
        {
          c = span[i];
          if (c != ' ' && c != ',' && c != '-')
          {
            break;
          }
          i++;
        }

        if (i >= span.Length)
        {
          break;
        }

        int start = i++;
        while (i < span.Length)
        {
          c = span[i];
          if (c == ' ' || c == ',' || c == '-')
          {
            break;
          }
          i++;
        }

        int value = GetEnglishWordValue(span.Slice(start, i - start), ref table);
        if (value < 0)
        {
          throw new ArgumentException(span.Slice(start, i - start).ToString());
        }

        ApplyWordValue(value, ref result, ref currentValue);
      }

      return result + currentValue;
    }
  }
}
