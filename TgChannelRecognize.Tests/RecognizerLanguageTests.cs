using TgChannelRecognize.Recognition;
using Xunit;

namespace TgChannelRecognize.Tests;

/// <summary>
/// Валидация языковых кодов tesseract: в командную строку tesseract попадают только
/// коды вида "eng", "rus", "chi_sim", "deu-1996" (защита от подстановки аргументов вроде "--dpi").
/// </summary>
public class RecognizerLanguageTests
{
    [Theory]
    [InlineData("eng")]
    [InlineData("rus")]
    [InlineData("osd")]
    [InlineData("chi_sim")]
    [InlineData("chi_tra")]
    [InlineData("deu-1996")]
    [InlineData("srp_latn")]
    public void IsValidLanguage_Accepts_Tesseract_Codes(string language)
    {
        Assert.True(Recognizer.IsValidLanguage(language));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("eng rus")]
    [InlineData("rus;rm")]
    [InlineData("--dpi")]
    [InlineData("-l")]
    [InlineData("EN")]
    [InlineData("Eng")]
    [InlineData("eng/../x")]
    [InlineData("script/Latin")]
    [InlineData("../eng")]
    [InlineData("eng\trus")]
    public void IsValidLanguage_Rejects_Unsafe_Or_Unknown_Codes(string language)
    {
        Assert.False(Recognizer.IsValidLanguage(language));
    }
}
