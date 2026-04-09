using OpenCvSharp;

namespace ZGIC_OCR.Services;

/// <summary>
/// Contrast enhancement (CLAHE on L channel) before OCR.
/// </summary>
public static class OcrImagePreprocessor
{
    /// <summary>Returns a new BGR <see cref="Mat"/>; caller must dispose.</summary>
    public static Mat EnhanceDocumentImage(Mat bgrInput)
    {
        if (bgrInput.Empty())
            return bgrInput.Clone();

        using var lab = new Mat();
        Cv2.CvtColor(bgrInput, lab, ColorConversionCodes.BGR2Lab);
        var channels = Cv2.Split(lab);
        try
        {
            using var clahe = Cv2.CreateCLAHE(clipLimit: 2.0, tileGridSize: new Size(8, 8));
            clahe.Apply(channels[0], channels[0]);
            Cv2.Merge(channels, lab);
            var enhanced = new Mat();
            Cv2.CvtColor(lab, enhanced, ColorConversionCodes.Lab2BGR);
            return enhanced;
        }
        finally
        {
            foreach (var c in channels)
                c.Dispose();
        }
    }
}
