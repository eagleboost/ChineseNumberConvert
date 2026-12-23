namespace ChineseNumberConvert;

using BenchmarkDotNet.Attributes;
using static ChineseToArabicMethod;

[MemoryDiagnoser]
public class Benchmark
{
  private const string ChineseNumber = "七千二百五十四万一千三百八十八";
  private const string EnglishNumber = "seventy-two million, five hundred and forty thousand, three hundred and eighty-eight";
  
  [Benchmark]
  public void CN_To_Arabic()
  {
    NumberConvert.ChineseToArabic(ChineseNumber);
  }

  [Benchmark]
  public void CN_To_Arabic_DeepSeekFlash()
  {
    NumberConvert.ChineseToArabic(ChineseNumber, DeepSeekFlash);
  }

  // [Benchmark]
  // public void CN_To_Arabic_GPT()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, Gpt);
  // }

  // [Benchmark]
  // public void CN_To_Arabic_DeepSeek()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, DeepSeek);
  // }
  
  [Benchmark]
  public void CN_To_Arabic_Claude()
  {
    NumberConvert.ChineseToArabic(ChineseNumber, Claude);
  }

  [Benchmark]
  public void CN_To_Arabic_Glm()
  {
    NumberConvert.ChineseToArabic(ChineseNumber, Glm);
  }
  
  // [Benchmark]
  // public void CN_To_Arabic_GPT5_v1()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, Gpt5V1);
  // }
  //
  // [Benchmark]
  // public void CN_To_Arabic_GPT5_v2()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, Gpt5V2);
  // }
  //
  // [Benchmark]
  // public void CN_To_Arabic_GPT5_v3()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, Gpt5V3);
  // }
  //
  // [Benchmark]
  // public void CN_To_Arabic_Grok_v2()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, GrokV2);
  // }
  //
  // [Benchmark]
  // public void CN_To_Arabic_Grok_v3()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, GrokV3);
  // }
  //
  // [Benchmark]
  // public void CN_To_Arabic_Grok_v4()
  // {
  //   NumberConvert.ChineseToArabic(ChineseNumber, GrokV4);
  // }
  
  [Benchmark]
  public void EN_To_Arabic_V1()
  {
    NumberConvert.EnglishToArabic(EnglishNumber);
  }
  
  [Benchmark]
  public void EN_To_Arabic_V2()
  {
    NumberConvert.EnglishToArabicStack(EnglishNumber);
  }

  [Benchmark]
  public void EN_To_Arabic_DeepSeek()
  {
    NumberConvert.EnglishToArabicImpl.ConvertEnglishToArabic_DeepSeek(EnglishNumber);
  }

  [Benchmark]
  public void EN_To_Arabic_Glm()
  {
    NumberConvert.EnglishToArabicImpl.ConvertEnglishToArabic_Glm(EnglishNumber);
  }
}
