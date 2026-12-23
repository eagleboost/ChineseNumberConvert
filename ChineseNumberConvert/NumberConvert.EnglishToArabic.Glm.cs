namespace ChineseNumberConvert;

using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

public static partial class NumberConvert
{
  public static partial class EnglishToArabicImpl
  {
    // ===== 算法（与 ConvertEnglishToArabic 语义一致）=====
    //   分隔符：空格、'-'、','（连续多个视为一个）；不区分大小写
    //   数字词                    → current += v（and 视为 v = 0）
    //   hundred                   → current *= 100
    //   thousand / million / billion → current *= v; total += current; current = 0
    //   其它词                    → ArgumentException（消息为该单词，小写）
    //   结束                      → total + current
    //
    // ===== 性能要点 =====
    // 1. 不 Replace / ToLower / Split：正常路径零堆分配。
    // 2. 不逐字符识别单词：每个单词一次读入开头 8 个字符（两个 64 位块，同时小写化），
    //    用完全哈希（乘法 + 移位）找到条目，再做一次掩码比较。
    // 3. 短字符串（< GlmEnShortMaxLen）走单趟扫描：用"前 3 个字母"的完全哈希查词族表，
    //    共享前缀的词族（six/sixteen/sixty、seven/seventeen/seventy …）由条目指向的"长变体"处理。
    // 4. 长字符串先用 SIMD（Vector256 / Vector128）一次生成"分隔符位图"，再按位图定位每个单词；
    //    单词的 (前 4 个字符的完全哈希, 长度) 直接索引到唯一条目，没有词族分支，单词之间也没有串行依赖。
    //    两条路径按实测交叉点切换。
    // 5. 所有表放在一块非托管内存里（约 19 KB）：地址永不移动、不经 GC、无需 pin。

    private const int GlmEnFamilyCount = 32;
    private const int GlmEnLongCount = 17;
    private const int GlmEnWordCount = 512;
    private const int GlmEnLongsOffset = GlmEnFamilyCount * 64;   // 词族条目按 64 字节对齐：下标只需移位，不用乘法
    private const int GlmEnWordsOffset = GlmEnLongsOffset + GlmEnLongCount * 40;

    private const ulong GlmEnFamilyHashK = 0x452C582D076BAE9D;   // (c0|c1<<16|c2<<32) * K >> 59 → 32 槽，21 个前缀无冲突
    private const ulong GlmEnWordHashK = 0x250723DBB6D7330DUL;   // (小写化的 4 字符块) * K >> 58 → 64 槽，33 个键无冲突
    private const ulong GlmEnLower = 0x0020002000200020;           // 每 4 个字符：'A'-'Z' → 'a'-'z'（'\0' → ' '）
    private const int GlmEnShortMaxLen = 28;                       // 实测交叉点：更短用单趟扫描，更长用 SIMD 位图

    private const byte KindAdd = 0;        // current += Val
    private const byte KindHundred = 1;    // current *= Val
    private const byte KindLarge = 2;      // current *= Val; total += current; current = 0

    // ---- 单趟扫描（短字符串）用的词族条目：填充到 64 字节 ----
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct GlmEnFamily
    {
      public ulong ExpQ0;    // 期望（小写化）的第 0..3 个字符
      public ulong MaskQ0;   // 必须匹配的字符（每字符 16 位）
      public ulong ExpQ1;    // 第 4..7 个字符（单词 ≤ 4 个字符时 MaskQ1 = 0）
      public ulong MaskQ1;
      public long Val;       // add 词的数值；hundred/large 词的乘数
      public byte Len;       // 短变体长度（0 = 没有短变体，只能走长变体）
      public byte Kind;
      public ushort LongOff; // 长变体对的字节偏移（0 = 没有）
    }

    // ---- 词族的"长变体"（-teen / -ty 等）：40 字节 ----
    [StructLayout(LayoutKind.Sequential)]
    private struct GlmEnLong
    {
      public ulong ExpQ0;
      public ulong MaskQ0;
      public ulong ExpQ1;
      public ulong MaskQ1;
      public byte Len;
      public byte Val;
      public byte Exp8;     // 第 9 个字符（仅 L = 9）
      public byte Mask8;    // L = 9 时为 0xFF，否则 0
    }

    // ---- SIMD 位图路径用的单词条目：(4 字符块哈希, 长度) 唯一索引：32 字节 ----
    [StructLayout(LayoutKind.Sequential)]
    private struct GlmEnWord
    {
      public ulong ExpQ0;    // 小写化的第 0..3 个字符（3 字母单词的第 4 个字符就是后面的分隔符，每种分隔符一个条目）
      public ulong ExpQ1;    // 第 4..7 个字符
      public ulong MaskQ1;   // 按长度取属于单词的那部分
      public int Mult;       // 1 / 100 / 10^k
      public int Add;        // add 词的数值，否则 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct GlmEnTables
    {
      public fixed byte Family[GlmEnFamilyCount * 64];
      public fixed byte Longs[GlmEnLongCount * 40];
      public fixed byte Words[GlmEnWordCount * 32];
    }

    // 表放在非托管内存里：地址永不移动，热路径可以放心使用裸指针。
    //（注意：.NET 11 上大体积的静态结构体字段实际分配在 GC 堆上并会被 GC 移动，
    //  用 Unsafe.AsPointer 取到的地址跨 GC 后会失效，所以不能把表放在静态字段里。）
    private static readonly nint GlmEnMem = CreateGlmEnTables();

    private static unsafe nint CreateGlmEnTables()
    {
      Check<GlmEnFamily>(64); Check<GlmEnLong>(40); Check<GlmEnWord>(32);
      var t = (GlmEnTables*)NativeMemory.AllocZeroed((nuint)sizeof(GlmEnTables));
      var family = (GlmEnFamily*)t->Family;
      var longs = (GlmEnLong*)t->Longs;
      var words = (GlmEnWord*)t->Words;
      var used = stackalloc bool[GlmEnFamilyCount];

      // 默认条目：永不匹配（q0 永不为 0）
      for (int i = 0; i < GlmEnFamilyCount; i++) { family[i].MaskQ0 = ulong.MaxValue; used[i] = false; }
      for (int i = 0; i < GlmEnLongCount; i++) longs[i].MaskQ0 = ulong.MaxValue;
      for (int i = 0; i < GlmEnWordCount; i++) words[i].ExpQ0 = 1;   // 不等于任何小写化的 4 字符块

      // ---------- 单趟扫描路径的表 ----------
      // 长变体对（下标 0 留空，使偏移 0 表示"没有长变体"）
      ushort lTwe = SetLongPair(longs, 1, "twelve", 12, "twenty", 20);
      ushort lThi = SetLongPair(longs, 3, "thirteen", 13, "thirty", 30);
      ushort lFif = SetLongPair(longs, 5, "fifteen", 15, "fifty", 50);
      ushort lFou = SetLongPair(longs, 7, "fourteen", 14, null, 0);
      ushort lSix = SetLongPair(longs, 9, "sixteen", 16, "sixty", 60);
      ushort lSev = SetLongPair(longs, 11, "seventeen", 17, "seventy", 70);
      ushort lEig = SetLongPair(longs, 13, "eighteen", 18, "eighty", 80);
      ushort lNin = SetLongPair(longs, 15, "nineteen", 19, "ninety", 90);

      SetEntry(family, used, "zero", 0, KindAdd);
      SetEntry(family, used, "one", 1, KindAdd);
      SetEntry(family, used, "two", 2, KindAdd);
      SetEntry(family, used, "ten", 10, KindAdd);
      SetFamily(family, used, "twe", -1, lTwe);
      SetEntry(family, used, "three", 3, KindAdd);
      SetFamily(family, used, "thi", -1, lThi);
      SetEntry(family, used, "thousand", 1000, KindLarge);
      SetEntry(family, used, "five", 5, KindAdd);
      SetFamily(family, used, "fift", -1, lFif);
      SetEntry(family, used, "forty", 40, KindAdd);
      SetFamily(family, used, "four", 4, lFou);
      SetFamily(family, used, "six", 6, lSix);
      SetFamily(family, used, "seven", 7, lSev);
      SetFamily(family, used, "eight", 8, lEig);
      SetEntry(family, used, "eleven", 11, KindAdd);
      SetFamily(family, used, "nine", 9, lNin);
      SetEntry(family, used, "hundred", 100, KindHundred);
      SetEntry(family, used, "and", 0, KindAdd);
      SetEntry(family, used, "million", 1_000_000, KindLarge);
      SetEntry(family, used, "billion", 1_000_000_000, KindLarge);

      // ---------- SIMD 位图路径的表 ----------
      SetWord(words, "zero", 1, 0); SetWord(words, "one", 1, 1); SetWord(words, "two", 1, 2); SetWord(words, "three", 1, 3);
      SetWord(words, "four", 1, 4); SetWord(words, "five", 1, 5); SetWord(words, "six", 1, 6); SetWord(words, "seven", 1, 7);
      SetWord(words, "eight", 1, 8); SetWord(words, "nine", 1, 9); SetWord(words, "ten", 1, 10); SetWord(words, "eleven", 1, 11);
      SetWord(words, "twelve", 1, 12); SetWord(words, "thirteen", 1, 13); SetWord(words, "fourteen", 1, 14); SetWord(words, "fifteen", 1, 15);
      SetWord(words, "sixteen", 1, 16); SetWord(words, "seventeen", 1, 17); SetWord(words, "eighteen", 1, 18); SetWord(words, "nineteen", 1, 19);
      SetWord(words, "twenty", 1, 20); SetWord(words, "thirty", 1, 30); SetWord(words, "forty", 1, 40); SetWord(words, "fifty", 1, 50);
      SetWord(words, "sixty", 1, 60); SetWord(words, "seventy", 1, 70); SetWord(words, "eighty", 1, 80); SetWord(words, "ninety", 1, 90);
      SetWord(words, "and", 1, 0);
      SetWord(words, "hundred", 100, 0);
      SetWord(words, "thousand", 1000, 0);
      SetWord(words, "million", 1_000_000, 0);
      SetWord(words, "billion", 1_000_000_000, 0);
      return (nint)t;

      static void Check<T>(int expected) where T : unmanaged
      {
        if (sizeof(T) != expected) throw new InvalidOperationException($"{typeof(T).Name} must be {expected} bytes");
      }
    }

    private static unsafe void SetEntry(GlmEnFamily* family, bool* used, string word, long val, byte kind)
    {
      int slot = FamilySlot(word);
      if (used[slot]) throw new InvalidOperationException($"hash collision at slot {slot}: {word}");
      used[slot] = true;
      family[slot] = new GlmEnFamily
      {
        ExpQ0 = Pack(word, 0), MaskQ0 = Mask(word.Length),
        ExpQ1 = Pack(word, 4), MaskQ1 = Mask(word.Length - 4),
        Val = val, Len = (byte)word.Length, Kind = kind, LongOff = 0,
      };
    }

    // 词族：word 是所有变体共享的前缀；shortVal < 0 表示没有短变体（如 twe-, thi-, fift-）
    private static unsafe void SetFamily(GlmEnFamily* family, bool* used, string word, int shortVal, ushort longOff)
    {
      int slot = FamilySlot(word);
      if (used[slot]) throw new InvalidOperationException($"hash collision at slot {slot}: {word}");
      used[slot] = true;
      family[slot] = new GlmEnFamily
      {
        ExpQ0 = Pack(word, 0), MaskQ0 = Mask(word.Length),
        ExpQ1 = Pack(word, 4), MaskQ1 = Mask(word.Length - 4),
        Val = shortVal < 0 ? 0 : shortVal,
        Len = shortVal < 0 ? (byte)0 : (byte)word.Length, Kind = KindAdd, LongOff = longOff,
      };
    }

    private static unsafe ushort SetLongPair(GlmEnLong* longs, int index, string a, int va, string? b, int vb)
    {
      longs[index] = LongVar(a, va);
      longs[index + 1] = b is null ? new GlmEnLong { MaskQ0 = ulong.MaxValue } : LongVar(b, vb);
      return (ushort)(sizeof(GlmEnLong) * index);   // 0 保留给"没有长变体"
    }

    private static GlmEnLong LongVar(string word, int val)
    {
      int len = word.Length;
      return new GlmEnLong
      {
        ExpQ0 = Pack(word, 0), MaskQ0 = Mask(len),
        ExpQ1 = Pack(word, 4), MaskQ1 = Mask(len - 4),
        Len = (byte)len, Val = (byte)val,
        Exp8 = len == 9 ? (byte)(word[8] | 0x20) : (byte)0,
        Mask8 = len == 9 ? (byte)0xFF : (byte)0,
      };
    }

    // 单词条目：(前 4 个字符, 长度) 唯一。3 字母单词的第 4 个字符是分隔符（'\0' 小写化后也是 ' '），每种各一个条目。
    private static unsafe void SetWord(GlmEnWord* words, string word, int mult, int add)
    {
      if (word.Length >= 4) Put(Pack(word, 0));
      else
      {
        Put(Pack(word, 0) | (ulong)' ' << 48);
        Put(Pack(word, 0) | (ulong)',' << 48);
        Put(Pack(word, 0) | (ulong)'-' << 48);
      }
      return;

      void Put(ulong q0)
      {
        int idx = (WordSlot(q0) << 3) | (word.Length & 7);
        if (words[idx].ExpQ0 != 1) throw new InvalidOperationException($"hash collision: {word}");
        words[idx] = new GlmEnWord { ExpQ0 = q0, ExpQ1 = Pack(word, 4), MaskQ1 = Mask(word.Length - 4), Mult = mult, Add = add };
      }
    }

    private static int FamilySlot(string word)
      => (int)((((ulong)word[0] | (ulong)word[1] << 16 | (ulong)word[2] << 32) * GlmEnFamilyHashK) >> 59);

    private static int WordSlot(ulong q0) => (int)((q0 * GlmEnWordHashK) >> 58);

    // 第 start..min(len, start+4)-1 个字符打包成一个 64 位块
    private static ulong Pack(string word, int start)
    {
      ulong r = 0;
      int end = Math.Min(word.Length, start + 4);
      for (int i = start; i < end; i++) r |= (ulong)(byte)(word[i] | 0x20) << (16 * (i - start));
      return r;
    }

    private static ulong Mask(int len) => len <= 0 ? 0UL : len >= 4 ? ulong.MaxValue : (1UL << (16 * len)) - 1UL;

    // 分隔符：' '、','、'-'（(',' | 1) == '-'）
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSep(int c) => c == ' ' || (c | 1) == '-';

    // 分隔符或终止符 '\0'
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSepOrEnd(int c) => c == ' ' || (c | 1) == '-' || c == 0;

    // 从 start 扫到下一个分隔符（或结尾），把整个单词作为异常消息抛出 —— 与默认实现一致
    [DoesNotReturn]
    private static void ThrowUnknown(ref char start, ref char bend)
    {
      int n = 0;
      while (!Unsafe.AreSame(ref Unsafe.Add(ref start, n), ref bend) && !IsSep(Unsafe.Add(ref start, n))) n++;
      ThrowWord(ref start, n);
    }

    [DoesNotReturn]
    private static void ThrowWord(ref char start, int len)
      => throw new ArgumentException(MemoryMarshal.CreateReadOnlySpan(ref start, len).ToString().ToLowerInvariant());

    private static readonly Vector256<ushort> GlmEnVSep256 = Vector256.Create((ushort)' ');
    private static readonly Vector256<ushort> GlmEnVHyph256 = Vector256.Create((ushort)'-');
    private static readonly Vector256<ushort> GlmEnVOne256 = Vector256.Create((ushort)1);
    private static readonly Vector128<ushort> GlmEnVSep128 = Vector128.Create((ushort)' ');
    private static readonly Vector128<ushort> GlmEnVHyph128 = Vector128.Create((ushort)'-');
    private static readonly Vector128<ushort> GlmEnVOne128 = Vector128.Create((ushort)1);

    /// <summary>
    /// 英文数字 → 阿拉伯数字（GLM 实现）：零堆分配。
    /// </summary>
    public static unsafe long ConvertEnglishToArabic_Glm(string englishNumber)
    {
      int len = englishNumber.Length;
      return len < GlmEnShortMaxLen ? ConvertShort(englishNumber, len) : ConvertLong(englishNumber, len);
    }

    // ====================== 单趟扫描（短字符串）======================
    private static unsafe long ConvertShort(string s, int len)
    {
      var family = (GlmEnFamily*)GlmEnMem;
      var longs = (GlmEnLong*)(GlmEnMem + GlmEnLongsOffset);
      ref char cur = ref MemoryMarshal.GetReference(s.AsSpan());
      ref char bend = ref Unsafe.Add(ref cur, len);
      long total = 0, current = 0;

      // 跳过前导分隔符
      int c = cur;
      while (IsSep(c)) { cur = ref Unsafe.Add(ref cur, 1); c = cur; }
      if (c == 0)
      {
        if (!Unsafe.AreSame(ref cur, ref bend)) ThrowUnknown(ref cur, ref bend);   // '\0' 只能出现在真正的结尾
        return 0;
      }

      for (;;)
      {
        int remaining = (int)Unsafe.ByteOffset(ref cur, ref bend) >> 1;
        if (remaining < 3) ThrowUnknown(ref cur, ref bend);           // 合法单词至少 3 个字符
        ref byte curB = ref Unsafe.As<char, byte>(ref cur);
        ulong q0 = Unsafe.ReadUnaligned<ulong>(ref curB) | GlmEnLower;                    // 第 0..3 个字符（小写化）
        ulong q1;
        if (remaining >= 7) q1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref curB, 8)) | GlmEnLower;   // 第 4..7 个字符
        else
        {
          // 读取字符串最后 4 个字符（含终止符），右移 (7 - remaining) 个字符对齐；越界部分为 0 → 小写化后成 ' '
          ref char last = ref Unsafe.Add(ref bend, -3);
          q1 = (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref last)) >> 1) >> ((7 - remaining) * 16 - 1) | GlmEnLower;
        }
        var e = family + (int)(((q0 & 0x0000FFFFFFFFFFFFUL) * GlmEnFamilyHashK) >> 59);
        ulong m = ((q0 ^ e->ExpQ0) & e->MaskQ0) | ((q1 ^ e->ExpQ1) & e->MaskQ1);
        if (m != 0) ThrowUnknown(ref cur, ref bend);

        long val = e->Val;
        int kind = e->Kind;
        int L = e->Len;
        c = Unsafe.Add(ref cur, L);
        if (!IsSepOrEnd(c))
        {
          // 短变体后面不是分隔符 → 只能是长变体
          if (e->LongOff == 0) ThrowUnknown(ref cur, ref bend);
          var v = (GlmEnLong*)((byte*)longs + e->LongOff);
          int c8 = remaining >= 9 ? (Unsafe.Add(ref cur, 8) | ' ') : ' ';
          m = ((q0 ^ v->ExpQ0) & v->MaskQ0) | ((q1 ^ v->ExpQ1) & v->MaskQ1)
            | (ulong)(uint)((c8 ^ (int)v->Exp8) & (int)v->Mask8);
          if (m != 0)
          {
            v++;
            m = ((q0 ^ v->ExpQ0) & v->MaskQ0) | ((q1 ^ v->ExpQ1) & v->MaskQ1)
              | (ulong)(uint)((c8 ^ (int)v->Exp8) & (int)v->Mask8);
            if (m != 0) ThrowUnknown(ref cur, ref bend);
          }
          L = v->Len;
          val = v->Val;
          kind = KindAdd;
          c = Unsafe.Add(ref cur, L);
          if (!IsSepOrEnd(c)) ThrowUnknown(ref cur, ref bend);
        }

        if (kind == KindAdd) current += val;
        else if (kind == KindHundred) current *= val;
        else { current *= val; total += current; current = 0; }

        // ---- 单词结尾：跳过单词和后面的分隔符 ----
        if (c == 0)
        {
          // 单词后面直接是 '\0'：必须是真正的结尾（字符串中间的 '\0' 属于单词的一部分 → 非法）
          if (!Unsafe.AreSame(ref Unsafe.Add(ref cur, L), ref bend)) ThrowUnknown(ref cur, ref bend);
          break;
        }
        cur = ref Unsafe.Add(ref cur, L + 1);
        c = cur;
        if (IsSep(c))
        {
          while (IsSep(c)) { cur = ref Unsafe.Add(ref cur, 1); c = cur; }
        }
        if (c == 0)
        {
          if (!Unsafe.AreSame(ref cur, ref bend)) ThrowUnknown(ref cur, ref bend);
          break;
        }
        // c 是下一个单词的首字符
      }

      return total + current;
    }

    // ====================== SIMD 分隔符位图（长字符串）======================
    // bit i (< n)：p[i] 是分隔符则为 1；i ≥ n 的位全为 1（结尾标记）
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SeparatorBits(ref char p, int n)
    {
      ulong bits = 0;
      int i = 0;
      if (n >= 16 && Vector256.IsHardwareAccelerated)
      {
        while (i + 16 <= n)
        {
          var v = Unsafe.ReadUnaligned<Vector256<ushort>>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref p, i)));
          bits |= (ulong)((Vector256.Equals(v, GlmEnVSep256) | Vector256.Equals(v | GlmEnVOne256, GlmEnVHyph256)).ExtractMostSignificantBits() & 0xFFFF) << i;
          i += 16;
        }
        // 剩余 1..15 个字符：读取这 64 字符窗口的最后 16 个字符（与已处理部分重叠，按位或是幂等的）
        if (i < n)
        {
          var w = Unsafe.ReadUnaligned<Vector256<ushort>>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref p, n - 16)));
          bits |= (ulong)((Vector256.Equals(w, GlmEnVSep256) | Vector256.Equals(w | GlmEnVOne256, GlmEnVHyph256)).ExtractMostSignificantBits() & 0xFFFF) << (n - 16);
        }
      }
      else if (n >= 8)
      {
        while (i + 8 <= n)
        {
          var v = Unsafe.ReadUnaligned<Vector128<ushort>>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref p, i)));
          bits |= (ulong)((Vector128.Equals(v, GlmEnVSep128) | Vector128.Equals(v | GlmEnVOne128, GlmEnVHyph128)).ExtractMostSignificantBits() & 0xFF) << i;
          i += 8;
        }
        if (i < n)
        {
          var w = Unsafe.ReadUnaligned<Vector128<ushort>>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref p, n - 8)));
          bits |= (ulong)((Vector128.Equals(w, GlmEnVSep128) | Vector128.Equals(w | GlmEnVOne128, GlmEnVHyph128)).ExtractMostSignificantBits() & 0xFF) << (n - 8);
        }
      }
      else
      {
        for (; i < n; i++) if (IsSep(Unsafe.Add(ref p, i))) bits |= 1UL << i;
      }
      return n >= 64 ? bits : bits | (~0UL << n);
    }

    private static unsafe long ConvertLong(string s, int len)
    {
      var words = (GlmEnWord*)(GlmEnMem + GlmEnWordsOffset);
      ref char p = ref MemoryMarshal.GetReference(s.AsSpan());
      ref char bend = ref Unsafe.Add(ref p, len);
      long total = 0, current = 0;

      // 每个窗口 64 个字符，但只处理起点 < 55 的单词：合法单词 ≤ 9 个字符，必然完整落在本窗口内；
      // 更晚开始的单词留给下一个窗口（窗口步进 55）。
      int b = 0;
      while (b < len)
      {
        int n = Math.Min(64, len - b);
        ulong bits = SeparatorBits(ref Unsafe.Add(ref p, b), n);
        int pos = 0;
        int limit = Math.Min(55, n);
        if (b > 0 && (bits & 1) == 0 && !IsSep(Unsafe.Add(ref p, b - 1)))
        {
          // 窗口开头落在一个单词中间（前一个字符也是单词字符）：这是上一个窗口已经处理过的单词的尾巴
          int tail = BitOperations.TrailingZeroCount(bits);
          bits >>= tail; pos += tail;
        }

        for (;;)
        {
          int lead = BitOperations.TrailingZeroCount(~bits);    // 前导分隔符 = 低位起的连续 1
          bits >>= lead; pos += lead;
          if (pos >= limit) break;                              // 没有单词了 / 留给下一个窗口
          int so = b + pos;                                     // 单词起点
          int wl = BitOperations.TrailingZeroCount(bits);       // 连续 0 的个数 = 单词长度（bits == 0 时为 64）
          bits >>= wl; pos += wl;
          if ((uint)(wl - 3) > 6) ThrowUnknown(ref Unsafe.Add(ref p, so), ref bend);   // 非法长度（触到满窗口末尾的单词必然 ≥ 10）

          // ---- 识别并累加（单词之后紧跟分隔符或结尾，由位图保证）----
          int remaining = len - so;
          ref char cur = ref Unsafe.Add(ref p, so);
          ref byte curB = ref Unsafe.As<char, byte>(ref cur);
          ulong q0 = Unsafe.ReadUnaligned<ulong>(ref curB) | GlmEnLower;
          ulong q1;
          if (remaining >= 7) q1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref curB, 8)) | GlmEnLower;
          else
          {
            // 读取字符串最后 4 个字符（含终止符），右移 (7 - remaining) 个字符对齐；越界部分为 0 → 小写化后成 ' '
            ref char last = ref Unsafe.Add(ref bend, -3);
            q1 = (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref last)) >> 1) >> ((7 - remaining) * 16 - 1) | GlmEnLower;
          }
          var e = words + ((WordSlot(q0) << 3) | (wl & 7));
          ulong m = (q0 ^ e->ExpQ0) | ((q1 ^ e->ExpQ1) & e->MaskQ1);
          if (wl == 9) m |= (ulong)(uint)((Unsafe.Add(ref cur, 8) | ' ') ^ 'n');   // 唯一的 9 字母单词 seventeen
          if (m != 0) ThrowWord(ref cur, wl);

          int mult = e->Mult;
          if (mult == 1) current += e->Add;
          else
          {
            current *= mult;
            if (mult != 100) { total += current; current = 0; }   // thousand / million / billion
          }
        }
        b += 55;
      }

      return total + current;
    }
  }
}
