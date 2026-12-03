using AALC.Runtime;
using AALC.Vision;
using OpenCvSharp;
using Xunit;

namespace AALC.Core.Tests;

public sealed class OcrModelTests
{
    [Fact]
    public void DefaultRecognitionModelReadsGameTextUsingItsEmbeddedDictionary()
    {
        var root = RepositoryPaths.Discover(AppContext.BaseDirectory)
            ?? throw new InvalidOperationException("找不到 OCR 模型和测试图片");
        var models = PageTextReader.ResolveModelPaths(Path.Combine(root, "assets", "models", "ocr"));
        Assert.Equal("PP-OCRv6_rec_small.onnx", Path.GetFileName(models.Recognizer));

        using var crop = Cv2.ImRead(Path.Combine(root, "assets", "images", "default", "zh_cn", "event", "very_high.png"));
        using var recognizer = new TextRecognizer(models.Recognizer);
        Assert.Equal("极高", recognizer.Recognize(crop).Text);
    }
}
