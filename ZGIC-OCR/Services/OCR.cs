using OpenCvSharp;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models;
using Sdcb.PaddleOCR.Models.Online;
using Sdcb.PaddleInference;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PDFtoImage;

namespace ZGIC_OCR.Services
{
    public class VehicleLicenseResult
    {
        public int Page { get; set; }
        public string? OwnerName { get; set; }
        public string? Address { get; set; }
        public string? FileNumber { get; set; }
        public string? RegistrationNumber { get; set; }
        public string? EngineNumber { get; set; }
        public string? ChassisNumber { get; set; }
        public string? VehicleMake { get; set; }
        public string? VehicleType { get; set; }
        public string? VehicleModel { get; set; }
        public string? Colour { get; set; }
        public string? Contact { get; set; }
        public string? EngineCapacity { get; set; }
        public string? LicenseFee { get; set; }
        public string? SmsRenewalFee { get; set; }
        public string? NetWeight { get; set; }
        public string? WeightOfLoadToCarry { get; set; }
        public string? NumberOfPersonsToCarry { get; set; }
        public string? EVregNumber { get; set; }
        public string? DateIssued { get; set; }
        public string? ExpiryDate { get; set; }
        public string? OldRegNumber { get; set; }
        public string? RawText { get; set; }
        public float Confidence { get; set; }
    }

    public interface IOcrService
    {
        Task<VehicleLicenseResult> ExtractVehicleLicenseAsync(byte[] imageBytes);
        Task<List<VehicleLicenseResult>> ExtractVehicleLicensesFromPdfAsync(byte[] pdfBytes);
    }

    public class OcrService : IOcrService, IDisposable
    {
        private readonly ILogger<OcrService> _logger;
        private readonly string _modelDirectory;
        private readonly int _detectorMaxSize;
        private readonly int _pdfRenderDpi;
        private readonly int _consumerCount;

        private static FullOcrModel? _model;
        private static readonly SemaphoreSlim _modelLock = new(1, 1);

        private QueuedPaddleOcrAll? _queue;
        private static readonly SemaphoreSlim _queueInitLock = new(1, 1);
        private static readonly object _engineConstructorLock = new();

        // Vehicle licenses have small text — keep at 2048 and match Detector.MaxSize below
        private const int MaxImageDimension = 2048;

        public OcrService(ILogger<OcrService> logger, IConfiguration config)
        {
            _logger = logger;
            _modelDirectory = config["PaddleOcr:ModelDirectory"] ?? @"C:\ocrmodels";
            _detectorMaxSize = int.TryParse(config["PaddleOcr:DetectorMaxSize"], out var ds) ? ds : 2048;
            _pdfRenderDpi = int.TryParse(config["PaddleOcr:PdfRenderDpi"], out var dpi) ? dpi : 150;
            _consumerCount = int.TryParse(config["PaddleOcr:ConsumerCount"], out var cc) ? cc : 2;

            // Prevent SEH crashes from multiple OpenMP library initializations (common with MKLDNN)
            Environment.SetEnvironmentVariable("KMP_DUPLICATE_LIB_OK", "TRUE");

            // Set model download/load directory before any DownloadAsync() calls
            Settings.GlobalModelDirectory = _modelDirectory;
        }

        private async Task<FullOcrModel> GetModelAsync()
        {
            if (_model != null) return _model;

            await _modelLock.WaitAsync();
            try
            {
                if (_model != null) return _model;

                bool modelsPresent = Directory.Exists(_modelDirectory) &&
                    Directory.EnumerateFiles(_modelDirectory, "*.pdmodel", SearchOption.AllDirectories).Any();

                if (modelsPresent)
                    _logger.LogInformation("PaddleOCR model found at {Dir}, loading...", _modelDirectory);
                else
                    _logger.LogInformation("Downloading PaddleOCR PP-OCRv5 server model to {Dir}...", _modelDirectory);

                _model = await OnlineFullModels.ChineseServerV5.DownloadAsync();
                _logger.LogInformation("PaddleOCR model ready.");
                return _model;
            }
            finally
            {
                _modelLock.Release();
            }
        }

        private async Task<QueuedPaddleOcrAll> GetQueueAsync()
        {
            if (_queue != null) return _queue;

            await _queueInitLock.WaitAsync();
            try
            {
                if (_queue != null) return _queue;

                var model = await GetModelAsync();
                int detMaxSize = _detectorMaxSize;

                int consumers = _consumerCount;
                _queue = new QueuedPaddleOcrAll(
                    () =>
                    {
                        // Lock ensures native predictors are created one-at-a-time to prevent SEH crashes
                        lock (_engineConstructorLock)
                        {
                            var engine = new PaddleOcrAll(model, PaddleDevice.Blas())
                            //var engine = new PaddleOcrAll(model, PaddleDevice.Mkldnn())
                            {
                                AllowRotateDetection = true,
                                Enable180Classification = true,
                            };
                            engine.Detector.MaxSize = detMaxSize;
                            return engine;
                        }
                    },
                    consumerCount: consumers,
                    boundedCapacity: consumers * 8
                );

                _logger.LogInformation(
                    "PaddleOCR engine queue ready (DetectorMaxSize={MaxSize}, Consumers={Consumers})",
                    detMaxSize, consumers);
                return _queue;
            }
            finally
            {
                _queueInitLock.Release();
            }
        }

        public async Task<VehicleLicenseResult> ExtractVehicleLicenseAsync(byte[] imageBytes)
        {
            try
            {
                var (text, confidence, regions) = await RunOcrOnImageAsync(imageBytes, applyPreprocessing: false);
                return ParseVehicleLicense(text, confidence, 1, regions);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "PaddleOCR processing failed");
                throw;
            }
        }

        public async Task<List<VehicleLicenseResult>> ExtractVehicleLicensesFromPdfAsync(byte[] pdfBytes)
        {
            int pageCount;
            using (var countStream = new MemoryStream(pdfBytes))
                pageCount = Conversion.GetPageCount(countStream);

            _logger.LogInformation("PDF has {PageCount} pages, rendering at {Dpi} DPI", pageCount, _pdfRenderDpi);

            // Step 1: Render all pages to PNG sequentially (PDF rendering is not thread-safe)
            var pageImages = new (int Page, byte[] PngBytes)[pageCount];
            for (int page = 0; page < pageCount; page++)
            {
                using var pdfStream = new MemoryStream(pdfBytes);
                using var pngStream = new MemoryStream();
                Conversion.SavePng(pngStream, pdfStream, (Index)page, leaveOpen: false, password: null, new RenderOptions(Dpi: _pdfRenderDpi));
                pageImages[page] = (page + 1, pngStream.ToArray());
            }

            // Step 2: OCR all pages concurrently — the queue handles engine-level parallelism
            var ocrTasks = pageImages.Select(async pi =>
            {
                var (pageNum, pngBytes) = pi;
                if (pngBytes.Length < 1000)
                {
                    _logger.LogWarning("Page {Page} appears blank, skipping", pageNum);
                    return new VehicleLicenseResult { Page = pageNum, RawText = "[Blank page]", Confidence = 0f };
                }

                try
                {
                    _logger.LogInformation("OCR page {Page}/{Total}", pageNum, pageCount);
                    var (text, confidence, regions) = await RunOcrOnImageAsync(pngBytes, applyPreprocessing: false);
                    return ParseVehicleLicense(text, confidence, pageNum, regions);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to process PDF page {Page}, skipping", pageNum);
                    return new VehicleLicenseResult
                    {
                        Page = pageNum,
                        RawText = $"[Error processing page: {ex.Message}]",
                        Confidence = 0f
                    };
                }
            });

            var results = await Task.WhenAll(ocrTasks);
            return [.. results.OrderBy(r => r.Page)];
        }

        /// <summary>
        /// Decodes, resizes, and optionally preprocesses imageBytes into a Mat ready for OCR.
        /// The caller owns the returned Mat and must dispose it.
        /// </summary>
        private Mat PrepareImageMat(byte[] imageBytes, bool applyPreprocessing)
        {
            var src = Cv2.ImDecode(imageBytes, ImreadModes.Color);

            if (src.Empty() || src.Width < 10 || src.Height < 10)
                return src;

            // Downscale only if the image exceeds MaxImageDimension
            int maxDim = Math.Max(src.Width, src.Height);
            if (maxDim > MaxImageDimension)
            {
                double scale = (double)MaxImageDimension / maxDim;
                var resized = new Mat();
                Cv2.Resize(src, resized, new Size(0, 0), scale, scale);
                src.Dispose();
                src = resized;
            }

            if (applyPreprocessing)
            {
                var preprocessed = OcrImagePreprocessor.EnhanceDocumentImage(src);
                src.Dispose();
                return preprocessed;
            }

            return src;
        }

        private async Task<(string Text, float Confidence, PaddleOcrResultRegion[] Regions)> RunOcrOnImageAsync(
            byte[] imageBytes, bool applyPreprocessing)
        {
            using var mat = PrepareImageMat(imageBytes, applyPreprocessing);

            if (mat.Empty() || mat.Width < 10 || mat.Height < 10)
            {
                _logger.LogWarning("Decoded image is empty or too small ({W}x{H}), skipping OCR",
                    mat.Width, mat.Height);
                return ("", 0f, Array.Empty<PaddleOcrResultRegion>());
            }

            var queue = await GetQueueAsync();
            var result = await queue.Run(mat);

            foreach (var region in result.Regions)
                _logger.LogInformation("Region: '{Text}' (score: {Score:F2})", region.Text, region.Score);

            float avgConfidence = result.Regions.Length > 0
                ? result.Regions.Average(r => r.Score)
                : 0f;
            if (float.IsNaN(avgConfidence) || float.IsInfinity(avgConfidence))
                avgConfidence = 0f;

            return (result.Text, avgConfidence, result.Regions);
        }

        public void Dispose()
        {
            _queue?.Dispose();
            _queue = null;
        }

        // ────────────────────────────────────────────────────────────────
        //  KNOWN-VALUE DICTIONARIES
        // ────────────────────────────────────────────────────────────────

        private static readonly HashSet<string> KnownColours = new(StringComparer.OrdinalIgnoreCase)
        {
            "White", "Red", "Blue", "Yellow", "Black", "Green", "Grey", "Gray",
            "Silver", "Brown", "Orange", "Purple", "Cream", "Gold", "Maroon",
            "Beige", "Wine", "Custom", "Ash"
        };

        private static readonly HashSet<string> KnownMakes = new(StringComparer.OrdinalIgnoreCase)
        {
            "DAF", "Toyota", "Honda", "Mercedes", "BMW", "Nissan", "Ford",
            "Hyundai", "Kia", "Volkswagen", "Peugeot", "Mitsubishi", "Isuzu",
            "MAN", "Volvo", "Scania", "Iveco", "Hino", "Fiat", "Renault",
            "Mazda", "Suzuki", "Lexus", "Audi", "Jeep", "Land", "Range",
            "Innoson", "Tata", "Ashok", "Sinotruck", "Sinotruk", "Changan",
            "JAC", "Foton", "Shacman", "XCMG", "Dongfeng", "Mack", "Kenworth",
            "Freightliner", "International", "Peterbilt", "Caterpillar"
        };

        private static readonly HashSet<string> KnownVehicleTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "Truck", "Lorry", "Saloon", "SUV", "Bus", "Van", "Pickup", "Sedan",
            "Minibus", "Coaster", "Trailer", "Tanker", "Tipper", "Ambulance",
            "Motorcycle", "Tricycle", "Taxi", "Carriage"
        };

        // Labels/noise that should never be captured as a field value
        private static readonly string[] LabelPrefixes = [
            "OWNER", "ADDRESS", "ADORESS", "AODRESS", "FILE", "REGISTRATION",
            "ENGINE", "CHASSIS", "CHASIS", "VEHICLE", "COLOUR", "COLOR",
            "CONTACT", "CAPACITY", "LICENSE", "LICENCE", "NET WEIGHT",
            "WEIGHT OF", "NO. OF", "NO.OF", "DATE ISSUED", "EXPIRY",
            "OLD REG", "OLD VEHICLE", "ISSUING", "AUTHORISING", "OFFICER",
            "SMS RENEWAL", "PRIVATE", "COMMERCIAL", "VEHICLELICEN",
            "REMOVE THIS", "HACKNEY", "TRANSACTION", "TRANSOC", "DATE", "STATE", "LAGOS",
            "PORTION", "GOVTNUM", "GOVT", "PIN", "REG.NUM", "REG NUM",
            "TRANS", "OCFION", "TIME"
        ];

        // Nigerian registration number: 2-3 letter state code + optional OCR-error letter + 1-3 digits
        // + optional OCR-error letter + 2 letter suffix. Requires at least one digit to exclude
        // common English words (VEHICLE, LICENSE, PORTION etc. which are 7-8 all-letter chars).
        // Uses negative lookahead (?![A-Z]) instead of \b at end to handle OCR noise
        // where a trailing digit is glued on (e.g. "FST746YK7" → captures "FST746YK").
        // Examples: FST891YK, SMK310YJ, KUJ01EQ, KUJO1EQ (O = OCR error for 0)
        private static readonly Regex RegNumberPattern = new(
            @"\b([A-Z]{2,3}[A-Z]?\d{1,3}[A-Z]?[A-Z]{2})(?![A-Z])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // VIN/Chassis: 17 alphanumeric characters — IgnoreCase handles OCR lowercase errors
        private static readonly Regex VinPattern = new(
            @"\b([A-Za-z0-9]{17})\b", RegexOptions.Compiled);

        // Date: dd/mm/yyyy, dd-mm-yyyy, OR ISO yyyy-mm-dd / yyyy/mm/dd
        private static readonly Regex DatePattern = new(
            @"(\d{4}[/\-]\d{1,2}[/\-]\d{1,2}|\d{1,2}[/\-]\d{1,2}[/\-]\d{4})", RegexOptions.Compiled);

        // ────────────────────────────────────────────────────────────────
        //  PARSER — VALUE-FIRST APPROACH
        // ────────────────────────────────────────────────────────────────

        internal VehicleLicenseResult ParseVehicleLicense(string rawText, float confidence, int page,
            PaddleOcrResultRegion[]? regions = null)
        {
            var result = new VehicleLicenseResult
            {
                Page = page,
                RawText = rawText.Trim(),
                Confidence = confidence
            };

            var lines = rawText.Replace("\r", "")
                               .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                               .Select(l => l.Trim())
                               .Where(l => l.Length > 0)
                               .ToArray();

            var rawBlob = string.Join("\n", lines);

            // ── Spatial zone split ──
            // Each license page has two zones: left receipt (vertical layout) and
            // right main license (horizontal table layout). Split by median X so each
            // field is extracted from the authoritative zone.
            PaddleOcrResultRegion[]? leftZone = null;
            PaddleOcrResultRegion[]? rightZone = null;
            if (regions is { Length: > 0 })
            {
                float midX = regions.Average(r => r.Rect.Center.X);
                leftZone  = regions.Where(r => r.Rect.Center.X <  midX).ToArray();
                rightZone = regions.Where(r => r.Rect.Center.X >= midX).ToArray();
            }

            // ── Pass 1: Format-based extraction ──

            result.RegistrationNumber = NormalizeRegistrationNumber(
                (rightZone != null
                    ? ExtractFieldSpatially(rightZone,
                        ["VEHICLE REG", "REG.NO", "REG NO", "REG NUMBER"],
                        IsRegistrationNumber, searchRight: true, searchBelow: false)
                    : null)
                ?? ExtractRegistrationNumber(rawBlob));

            result.ChassisNumber =
                (rightZone != null
                    ? ExtractFieldSpatially(rightZone,
                        ["CHASIS", "CHASSIS"],
                        IsChassisNumber, searchRight: true, searchBelow: false)
                    : null)
                ?? ExtractChassisNumber(rawBlob);

            result.FileNumber = ExtractFileNumber(rawBlob);

            result.EngineNumber = NormalizeEngineNumber(
                (rightZone != null
                    ? ExtractFieldSpatially(rightZone,
                        ["ENGINE NO", "ENGINE NUMBER"],
                        IsEngineNumber, searchRight: true, searchBelow: false)
                    : null)
                ?? ExtractEngineNumber(lines),
                result.ChassisNumber);

            ExtractDates(rawBlob, lines, result);

            // ── Pass 2: Dictionary-based extraction ──

            result.Colour =
                (rightZone != null
                    ? ExtractFieldSpatially(rightZone,
                        ["COLOUR", "COLOR", "COLOUR NAME", "COLUR"],
                        t => Regex.Split(t, @"[\s,]+").Any(w => KnownColours.Contains(w)),
                        searchRight: true, searchBelow: true)
                    : null)
                ?? ExtractFromDictionary(lines, KnownColours);
            result.VehicleMake = ExtractVehicleMake(lines);

            result.VehicleType =
                (rightZone != null
                    ? ExtractFieldSpatially(rightZone,
                        ["VEHICLE TYPE", "VEHICLE MODEL", "TYPE", "MODEL"],
                        t => Regex.Split(t, @"[\s,]+").Any(w =>
                            KnownVehicleTypes.Contains(w) ||
                            KnownVehicleTypes.Any(k => w.StartsWith(k, StringComparison.OrdinalIgnoreCase)
                                                       && w.Length <= k.Length + 2)),
                        searchRight: true, searchBelow: false)
                    : null)
                ?? ExtractFromDictionary(lines, KnownVehicleTypes, allowPrefix: true);

            result.VehicleModel = ExtractVehicleModel(rawBlob) ?? result.VehicleType;

            // ── Pass 3: Positional extraction ──

            result.OwnerName =
                (leftZone != null
                    ? ExtractFieldSpatially(leftZone,
                        ["OWNER", "OWNERS NAME", "OWNERS"],
                        IsValidName, searchRight: false, searchBelow: true)
                    : null)
                ?? ExtractOwnerName(lines);

            result.Address = ExtractAddress(lines);

            // ── Pass 4: Label-based (relaxed) for remaining fields ──

            // Build a blob restricted to the left/top panel (before HACKNEY section)
            // to avoid cross-contamination from Hackney Permit fees
            var leftPanelBlob = GetLeftPanelBlob(rawBlob);

            result.Contact =
                (rightZone != null
                    ? ExtractFieldSpatially(rightZone,
                        ["CONTACT"],
                        IsPhoneNumber, searchRight: true, searchBelow: false)
                    : null)
                ?? FirstMatch(rawBlob,
                    @"CONTACT\s*[:\s]*\n?\s*(\d{7,15})",
                    @"\b(0\d{10})\b");
            result.Contact = result.Contact?.Replace(" ", "").Replace("-", "");

            result.EngineCapacity = FirstMatch(rawBlob,
                @"ENGINE\s*CAPACITY\s*[:\.\s]*(\d+\.\d+\s*[\-–]\s*\d+(?:\.\d+)?)",
                @"[Cc]apac\w*\s*[:\.\s]*(\d+\.\d+\s*[\-–]\s*\d+(?:\.\d+)?)",
                @"[Cc]apac\w*\s*[:\.\s]*(\d+\.\d+)",
                @"(?:Btw|BTW)\s*([\d\.]+\s*[\-–]\s*[\d\.]+)");

            result.LicenseFee = ExtractFee(leftPanelBlob, "LICEN");
            result.SmsRenewalFee = ExtractFee(leftPanelBlob, "SMS");

            result.NetWeight = FirstMatch(rawBlob,
                @"NET\s*WEIGHT\s*[:\s]*(\d[\d,\.]+)");

            result.WeightOfLoadToCarry = LastMatch(rawBlob,
                @"WEIGHT\s*(?:OF\s*)?LOAD\s*TO\s*CARRY\s*[:\s]*(\d[\d,\.]+)");

            result.NumberOfPersonsToCarry = FirstMatch(rawBlob,
                @"NO\.?\s*OF\s*PERSON\s*S?\s*TO\s*CARRY\s*[:\s]*(\d+)");

            result.EVregNumber =
                (leftZone != null
                    ? ExtractFieldSpatially(leftZone,
                        ["EVREG", "EVREGNO", "EVREGN"],
                        IsEvregNumber, searchRight: false, searchBelow: true)
                    : null)
                ?? FirstMatch(rawBlob,
                    @"[Ee]?\s*V\s*REG\s*\.?\s*N?O?\.?\s*[:\s]*([A-Z]{2}\d{10,})");

            // Old reg must look like a plate (alphanumeric code, not a plain English word)
            result.OldRegNumber = FirstMatch(rawBlob,
                @"OLD\s*REG\.?\s*N?O?\.?\s*[:\s]+([A-Z]{2,4}[0-9][A-Z0-9]{1,5}[A-Z]{1,3})\b");

            if (result.RegistrationNumber != null && result.ChassisNumber != null
                && result.ChassisNumber.StartsWith(result.RegistrationNumber, StringComparison.OrdinalIgnoreCase))
                result.RegistrationNumber = null;

            _logger.LogInformation("Page {Page}: Reg={Reg}, Owner={Owner}, Chassis={Chassis}",
                page, result.RegistrationNumber ?? "—", result.OwnerName ?? "—", result.ChassisNumber ?? "—");

            return result;
        }

        // ────────────────────────────────────────────────────────────────
        //  FORMAT-BASED EXTRACTORS
        // ────────────────────────────────────────────────────────────────

        private static string? ExtractRegistrationNumber(string rawBlob)
        {
            var freq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Collect all VINs so we can reject plate candidates that are VIN prefixes
            var docVins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match vm in VinPattern.Matches(NormalizeOcrChars(rawBlob)))
            {
                if (IsValidVin(vm.Groups[1].Value))
                    docVins.Add(vm.Groups[1].Value.ToUpperInvariant());
            }

            // Strategy 1: word-boundary matches
            foreach (Match m in RegNumberPattern.Matches(rawBlob))
                AddRegCandidate(freq, m.Groups[1].Value, docVins);

            // Strategy 2: label-aware — catches plates glued to label text
            foreach (Match m in Regex.Matches(rawBlob,
                @"(?:REG|RCG|REGISTRATION)[.\s]*(?:NUMBER|NUMBE|NUMB|NUM|NUN|NO\.?)[.\s:]*([A-Z]{2,3}[A-Z]?\d{1,3}[A-Z]?[A-Z]{2})",
                RegexOptions.IgnoreCase))
                AddRegCandidate(freq, m.Groups[1].Value, docVins);

            // Strategy 3: label-tail aware — catches OCR fragments like "erFKJ895XM",
            // "umberMEK369XB", "berTTD99YL" where the start of "Number" is dropped.
            foreach (Match m in Regex.Matches(rawBlob,
                @"(?:^|[\s\.\:\-])(?:UMBER|MBER|BER|ER)[.\s:]*([A-Z]{2,3}[A-Z]?\d{1,3}[A-Z]?[A-Z]{2})(?![A-Z])",
                RegexOptions.IgnoreCase))
                AddRegCandidate(freq, m.Groups[1].Value, docVins);

            // Strategy 4: line-by-line scan near "Registration" label.
            // Skips PINs (long digit runs), VINs (17 chars), and noise lines so the
            // real plate is found even when junk sits between the label and the value.
            var lines = rawBlob.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!Regex.IsMatch(lines[i], @"REGISTR|REG[\.\s]*N", RegexOptions.IgnoreCase))
                    continue;
                for (int j = i; j < Math.Min(i + 7, lines.Length); j++)
                {
                    var line = lines[j].Trim();
                    if (Regex.IsMatch(line, @"^\d{10,}$")) continue;
                    var norm = NormalizeOcrChars(line);
                    if (norm.Length == 17 && norm.All(char.IsLetterOrDigit)
                        && IsValidVin(norm)) continue;
                    if (Regex.IsMatch(line, @"REMOVE|PORTION", RegexOptions.IgnoreCase)) continue;
                    var pm = RegNumberPattern.Match(line);
                    if (pm.Success)
                        AddRegCandidate(freq, pm.Groups[1].Value, docVins);
                }
                break;
            }

            if (freq.Count == 0) return null;

            return freq.OrderByDescending(kv => kv.Value)
                .ThenByDescending(kv => kv.Key.Length)
                .First().Key.ToUpperInvariant();
        }

        private static void AddRegCandidate(Dictionary<string, int> freq, string? candidate,
            HashSet<string>? docVins = null)
        {
            var normalized = NormalizeRegistrationNumber(candidate);
            if (normalized == null) return;
            // Reject candidates that are prefixes of VINs found in the document
            if (docVins != null && docVins.Any(vin =>
                vin.StartsWith(normalized, StringComparison.OrdinalIgnoreCase)))
                return;
            freq[normalized] = freq.GetValueOrDefault(normalized) + 1;
        }

        private static string? NormalizeRegistrationNumber(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var upper = text.Trim().ToUpperInvariant();

            var direct = RegNumberPattern.Match(upper);
            if (direct.Success)
                return direct.Groups[1].Value.ToUpperInvariant();

            var labelAware = Regex.Match(upper,
                @"(?:REG|RCG|REGISTRATION)[.\s]*(?:NUMBER|NUMBE|NUMB|NUM|NUN|NO\.?)[.\s:]*([A-Z]{2,3}[A-Z]?\d{1,3}[A-Z]?[A-Z]{2})",
                RegexOptions.IgnoreCase);
            if (labelAware.Success)
                return labelAware.Groups[1].Value.ToUpperInvariant();

            var tailAware = Regex.Match(upper,
                @"(?:^|[\s\.\:\-])(?:UMBER|MBER|BER|ER)[.\s:]*([A-Z]{2,3}[A-Z]?\d{1,3}[A-Z]?[A-Z]{2})(?![A-Z])",
                RegexOptions.IgnoreCase);
            if (tailAware.Success)
                return tailAware.Groups[1].Value.ToUpperInvariant();

            return null;
        }

        private static string NormalizeOcrChars(string text) =>
            text.Replace('$', 'S').Replace('@', 'A').Replace('&', 'B');

        private static string? ExtractChassisNumber(string rawBlob)
        {
            var normalized = NormalizeOcrChars(rawBlob);
            var vins = new List<string>();

            // Strategy 1: Standard word-boundary match
            foreach (Match m in VinPattern.Matches(normalized))
            {
                var val = m.Groups[1].Value;
                if (IsValidVin(val))
                    vins.Add(val);
            }

            // Strategy 2: VIN glued to label (e.g. "ChassisNumberXLRTE47MS0E819019")
            var gluedMatch = Regex.Match(normalized,
                @"(?:CHASSIS|CHASIS|CHASS[A-Z]*)\s*(?:NUMBER|NUMBE|NUM|NO\.?)\s*[:.\s]*([A-Za-z0-9]{17})",
                RegexOptions.IgnoreCase);
            if (gluedMatch.Success && IsValidVin(gluedMatch.Groups[1].Value))
                vins.Add(gluedMatch.Groups[1].Value);

            if (vins.Count == 0) return null;

            var freq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in vins)
                freq[v.ToUpperInvariant()] = freq.GetValueOrDefault(v.ToUpperInvariant()) + 1;

            return freq.OrderByDescending(kv => kv.Value).First().Key;
        }

        private static bool IsValidVin(string val)
        {
            bool hasLetters = val.Any(char.IsLetter);
            bool hasDigits = val.Any(char.IsDigit);
            int digitCount = val.Count(char.IsDigit);
            // Reject fused label+value strings (e.g. "REGNUMDESLSD635YK" where OCR merges
            // the "REG NUM DES" label with the plate into exactly 17 chars).
            if (Regex.IsMatch(val, @"^(REG|NUM|DES|CHASS|VEHICL|ENGINE|OWNER|ADDR)",
                RegexOptions.IgnoreCase))
                return false;
            return hasLetters && hasDigits && digitCount < 14;
        }

        private static string? ExtractFileNumber(string rawBlob)
        {
            // File numbers are 5-8 digits near a "File" keyword.
            // Handle OCR typos: "Fite" (t instead of l), "Flle" (l instead of i), "He Number" (F dropped)
            return FirstMatch(rawBlob,
                // Direct: label immediately followed by digits (handles "File Number\n10319097")
                @"F[IiLl]?[LlTt]?[Ee]\s*N(?:UMBER|O\.?|OMBE)\s*[:\.\s]*(\d{5,8})\b",
                // "He Number" — OCR drops the "Fil" prefix entirely
                @"\bHe\s+Number\s*[:\.\s]*(\d{5,8})\b",
                // One intervening line (e.g. "File Number\nPIN85...\n6405854")
                @"F[IiLl]?[LlTt]?[Ee]\s*N\w*\s*\n[^\n]+\n\s*(\d{5,8})\b",
                // Compact: "FileNumber\n10319097" or single-word label variation
                @"F[IiLl]?[LlTt]?[Ee]\s*N\w*\s*\n\s*(\d{5,8})\b");
        }

        private static string? ExtractEngineNumber(string[] lines)
        {
            // Pre-scan: catch NIL on mangled engine label lines like "ine NumberNIL"
            for (int i = 0; i < lines.Length; i++)
            {
                if (Regex.IsMatch(lines[i],
                    @"(?:ENGINE|NGINE|GINE|INE)\s*N\w*\s*\.?\s*NIL",
                    RegexOptions.IgnoreCase))
                    return "NIL";
            }

            for (int i = 0; i < lines.Length; i++)
            {
                var upper = lines[i].ToUpperInvariant();

                // Match full "ENGINE N…" or partial labels "NGINE N…", "GINE N…"
                bool isEngineLabel =
                    upper.Contains("ENGINE") && Regex.IsMatch(upper, @"N(?:UMBE?R?|UMCE|IL)");
                if (!isEngineLabel)
                    isEngineLabel = Regex.IsMatch(upper,
                        @"(?:NGINE|GINE)\s*N(?:UMBE?R?|UMCE|IL)");
                if (!isEngineLabel) continue;

                // NIL on same line
                if (Regex.IsMatch(lines[i], @"NIL\b|N/A\b|ENIL\b", RegexOptions.IgnoreCase))
                    return "NIL";

                // Same-line value with separator
                var m = Regex.Match(lines[i],
                    @"ENGINE\s*N[A-Z]*\b\s*[:\.\s]+([A-Z0-9\-]{4,})",
                    RegexOptions.IgnoreCase);

                // Same-line value glued to label (no separator, value starts with digit)
                if (!m.Success)
                    m = Regex.Match(lines[i],
                        @"(?:ENGINE|NGINE|GINE)\s*(?:NUMBER|NUMBE|NUMB|NUM)\s*[:\.\s]*(\d[\w\-]{3,})",
                        RegexOptions.IgnoreCase);

                if (m.Success)
                {
                    var val = NormalizeEngineNumber(m.Groups[1].Value);
                    if (val != null) return val;
                }

                // Check lines before AND after label for NIL (widened window)
                bool nilFound = false;
                for (int j = Math.Max(0, i - 2); j < Math.Min(i + 6, lines.Length); j++)
                {
                    if (j == i) continue;
                    var trimmed = lines[j].Trim().ToUpperInvariant();
                    if (trimmed is "NIL" or "NAL" or "ENIL" or "NILA" or "N/A" or "NA"
                        || Regex.IsMatch(trimmed, @"^E?NIL[A-Z]?$"))
                    { nilFound = true; break; }
                }
                if (nilFound) return "NIL";

                // Scan next 5 lines for an actual engine number value
                for (int j = i + 1; j < Math.Min(i + 6, lines.Length); j++)
                {
                    var next = lines[j].Trim();
                    var normalized = NormalizeEngineNumber(next);
                    if (normalized != null)
                        return normalized;
                }

                // Don't return null — try the next "Engine" label occurrence
            }

            // Fallback: OEM engine patterns near any line containing "ENGINE"
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].ToUpperInvariant().Contains("ENGINE")) continue;
                for (int j = Math.Max(0, i - 1); j < Math.Min(i + 6, lines.Length); j++)
                {
                    var line = lines[j].Trim();
                    var oemMatch = Regex.Match(line,
                        @"((?:FIAT|FEAT)\d[\w]{8,}|F4AE\w{6,}|821042[\w]{6,})",
                        RegexOptions.IgnoreCase);
                    if (oemMatch.Success)
                    {
                        var val = NormalizeEngineNumber(oemMatch.Groups[1].Value);
                        if (val != null) return val;
                    }
                }
            }

            return null;
        }

        private static void ExtractDates(string rawBlob, string[] lines, VehicleLicenseResult result)
        {
            const string dateRx = @"(\d{4}[/\-]\d{1,2}[/\-]\d{1,2}|\d{1,2}[/\-]\d{1,2}[/\-]\d{4})";

            // Strategy 1: Label-based (handles merged text like "Issued15/11/2024" and ISO "2026-03-10")
            result.DateIssued = FirstMatch(rawBlob,
                @"DATE\s*ISS?UE[D ]?\s*[:\.\s]*" + dateRx,
                @"ISS?UE[D ]?\s*[:\.\s]*" + dateRx,
                @"[Dd]ate\s*[Ii](?:ss?ue|496e)[d ]?\s*[:\.\s]*" + dateRx);

            result.ExpiryDate = FirstMatch(rawBlob,
                @"EXPIRY\s*DATE\s*[:\.\s]*" + dateRx,
                @"EXP(?:IRY|[IC]RY)\s*[Dd]?\s*[Aa]?[Tt]?[Ee]?\s*[:\.\s]*" + dateRx,
                @"[Ee]xp\w*[Dd]ate\s*[:\.\s]*" + dateRx,
                // Handle OCR typos: "Exciry", "xpiry Dae", "xpiryDate"
                @"[Ee]?x\w{0,5}[Dd]\w{0,3}\s*[:\.\s]*" + dateRx);

            // Strategy 1b: Handle garbled dates where separator is missing
            // e.g. "15/1112025" → "15/11/2025", "15/117/2024" → skip (ambiguous)
            if (result.ExpiryDate == null)
            {
                var garbled = FirstMatch(rawBlob,
                    @"[Ee]xp\w*\s*[Dd]?\w*\s*[:\.\s]*(\d{1,2}/\d{2})(\d{4})\b",
                    @"[Ee]xp\w*\s*[Dd]?\w*\s*[:\.\s]*(\d{1,2}\-\d{2})(\d{4})\b");
                if (garbled != null)
                {
                    // garbled captured group 1 is "dd/mm", need to also get year
                    var gm = Regex.Match(rawBlob,
                        @"[Ee]xp\w*\s*[Dd]?\w*\s*[:\.\s]*(\d{1,2})[/\-](\d{2})(\d{4})\b");
                    if (gm.Success)
                    {
                        result.ExpiryDate = $"{gm.Groups[1].Value}/{gm.Groups[2].Value}/{gm.Groups[3].Value}";
                    }
                }
            }

            // Strategy 2: If either is still null, collect all dates and disambiguate
            if (result.DateIssued == null || result.ExpiryDate == null)
            {
                var allDates = DatePattern.Matches(rawBlob)
                    .Select(m => m.Groups[1].Value)
                    .Distinct()
                    .Select(d => (text: d, parsed: TryParseDate(d)))
                    .Where(d => d.parsed.HasValue)
                    .OrderBy(d => d.parsed!.Value)
                    .ToList();

                if (allDates.Count >= 2)
                {
                    var earliest = allDates.First();
                    var latest = allDates.Last();

                    // Only assign if the dates are different (issued < expiry)
                    if (earliest.parsed != latest.parsed)
                    {
                        result.DateIssued ??= earliest.text;
                        result.ExpiryDate ??= latest.text;
                    }
                }
                else if (allDates.Count == 1)
                {
                    // Single date — try to guess from context
                    result.DateIssued ??= allDates[0].text;
                }
            }

            // Strategy 3: If expiry is still null but we have issued date,
            // look for a year that's 1 year ahead (common pattern: issued 2024, expiry 2025)
            if (result.ExpiryDate == null && result.DateIssued != null)
            {
                var issuedDt = TryParseDate(result.DateIssued);
                if (issuedDt.HasValue)
                {
                    int expiryYear = issuedDt.Value.Year + 1;
                    // Search for any occurrence of the expiry year near "expir" text
                    var ym = Regex.Match(rawBlob,
                        @"[Ee]xp\w*\s*[Dd]?\w*\s*[:\.\s]*\S*?" + expiryYear);
                    if (ym.Success)
                    {
                        // Reconstruct: same day/month as issued, next year
                        result.ExpiryDate = issuedDt.Value.AddYears(1).ToString("dd/MM/yyyy");
                    }
                }
            }
        }

        private static DateTime? TryParseDate(string text)
        {
            string[] formats = ["d/M/yyyy", "dd/MM/yyyy", "d-M-yyyy", "dd-MM-yyyy",
                                "yyyy-MM-dd", "yyyy/MM/dd", "d/MMM/yyyy", "dd/MMM/yyyy"];
            if (DateTime.TryParseExact(text, formats,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var dt))
                return dt;
            return null;
        }

        // ────────────────────────────────────────────────────────────────
        //  DICTIONARY-BASED EXTRACTORS
        // ────────────────────────────────────────────────────────────────

        private static string? ExtractFromDictionary(string[] lines, HashSet<string> dictionary,
            bool allowPrefix = false)
        {
            foreach (var line in lines)
            {
                var words = Regex.Split(line, @"[\s:,;\.]+");
                foreach (var word in words)
                {
                    if (word.Length < 2) continue;
                    if (dictionary.Contains(word))
                        return CapitalizeFirst(word);

                    if (allowPrefix)
                    {
                        var match = dictionary.FirstOrDefault(d =>
                            word.StartsWith(d, StringComparison.OrdinalIgnoreCase) &&
                            word.Length <= d.Length + 2);
                        if (match != null)
                            return CapitalizeFirst(match);
                    }
                }
            }
            return null;
        }

        private static string? ExtractVehicleModel(string rawBlob)
        {
            // "Vehicle Model: Truck", "Vehicle Model Truck", "Vehicle Model-Truck"
            // Capture the word after "Vehicle Model" but only accept known vehicle types
            foreach (Match m in Regex.Matches(rawBlob,
                @"VEHICLE\s*MODEL\s*[:\-\.\s]+(\w+)", RegexOptions.IgnoreCase))
            {
                var word = m.Groups[1].Value;
                if (KnownVehicleTypes.Contains(word) ||
                    KnownVehicleTypes.Any(k => word.StartsWith(k, StringComparison.OrdinalIgnoreCase)
                                               && word.Length <= k.Length + 2))
                    return CapitalizeFirst(word);
            }
            return null;
        }

        private static string? ExtractVehicleMake(string[] lines)
        {
            // First try: find a known make near "Vehicle Make" label
            for (int i = 0; i < lines.Length; i++)
            {
                var upper = lines[i].ToUpperInvariant();
                if (!upper.Contains("MAKE")) continue;

                // Check same line for known make
                var words = Regex.Split(lines[i], @"[\s:,;\.]+");
                foreach (var word in words)
                {
                    if (KnownMakes.Contains(word))
                        return word.ToUpperInvariant();
                }

                // Check next 2 lines
                for (int j = i + 1; j < Math.Min(i + 3, lines.Length); j++)
                {
                    var nextWords = Regex.Split(lines[j], @"[\s:,;\.]+");
                    foreach (var word in nextWords)
                    {
                        if (KnownMakes.Contains(word))
                            return word.ToUpperInvariant();
                    }
                }
            }

            // Fallback: scan all lines for any known make
            return ExtractFromDictionary(lines, KnownMakes)?.ToUpperInvariant();
        }

        // ────────────────────────────────────────────────────────────────
        //  POSITIONAL EXTRACTORS
        // ────────────────────────────────────────────────────────────────

        private static string? ExtractOwnerName(string[] lines)
        {
            // Find first "Owner's Name" label
            int labelIdx = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                var upper = lines[i].ToUpperInvariant();
                if (upper.Contains("OWNER") && (upper.Contains("NAME") || upper.Contains("NAM")))
                {
                    // Check for inline value: "Owner's Name: Mr.Fouani Nig Ltd"
                    var m = Regex.Match(lines[i], @"(?:OWNER'?S?\.?\s*N\w*\s*[:\.]?\s*)(.+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var inline = m.Groups[1].Value.Trim();
                        if (inline.Length > 2 && IsValidName(inline))
                            return CleanName(inline);
                    }
                    labelIdx = i;
                    break;
                }
            }

            if (labelIdx < 0) return null;

            // Collect all valid name candidates in the next few lines
            // Prefer multi-word names over single-word all-caps tokens (which are often OCR noise)
            string? singleWordFallback = null;
            for (int i = labelIdx + 1; i < Math.Min(labelIdx + 5, lines.Length); i++)
            {
                var candidate = lines[i].Trim();
                if (candidate.Length < 3) continue;
                if (IsLikelyLabel(candidate)) break;
                if (!IsValidName(candidate)) continue;

                bool isMultiWord = candidate.Contains(' ') || candidate.Contains('.');
                if (isMultiWord)
                    return CleanName(candidate);

                // Single word — keep as fallback but keep looking
                singleWordFallback ??= candidate;
            }

            return singleWordFallback != null ? CleanName(singleWordFallback) : null;
        }

        private static bool IsValidName(string text)
        {
            var upper = text.ToUpperInvariant().Trim();

            // Reject known labels
            if (IsLikelyLabel(upper)) return false;

            // Reject if it contains "STATE", "LICENSE", "HACKNEY", "PERMIT", "PORTION"
            string[] rejectWords = ["STATE", "LICENSE", "LICENCE", "HACKNEY", "PERMIT",
                                    "PORTION", "VEHICLE LIC", "TRUCK", "RECEIPT"];
            if (rejectWords.Any(w => upper.Contains(w))) return false;

            // Must have at least 3 letters
            int letterCount = text.Count(char.IsLetter);
            return letterCount >= 3;
        }

        private static string? ExtractAddress(string[] lines)
        {
            // Find first "Address" label, then collect the next line that looks like a street address
            int labelIdx = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                var upper = lines[i].ToUpperInvariant();
                if (Regex.IsMatch(upper, @"^A[DO]*R?E?S{1,2}\.?[:\.]?$") ||
                    upper == "ADDRESS:" || upper == "ADDRESS" || upper == "ADDRESS.")
                {
                    labelIdx = i;
                    break;
                }
                // "Address: 11/13..." inline
                var m = Regex.Match(lines[i], @"^A[Dd][Dd]?[Rr]?[Ee]?[Ss]{1,2}\.?\s*[:\.\s]\s*(.+)", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    var val = m.Groups[1].Value.Trim();
                    if (IsAddressLike(val))
                    {
                        labelIdx = i;
                        return CollectAddressLines(lines, labelIdx, val);
                    }
                }
            }

            if (labelIdx >= 0)
            {
                // Scan next lines for address content
                for (int i = labelIdx + 1; i < Math.Min(labelIdx + 6, lines.Length); i++)
                {
                    var line = lines[i].Trim();
                    if (line.Length < 3) continue;
                    if (IsAddressLike(line))
                        return CollectAddressLines(lines, i, null);
                }
            }

            // Fallback: find first line with street keywords
            for (int i = 0; i < lines.Length; i++)
            {
                if (IsAddressLike(lines[i]))
                    return CollectAddressLines(lines, i, null);
            }

            return null;
        }

        private static bool IsAddressLike(string text)
        {
            var upper = text.ToUpperInvariant();

            // Reject lines containing transaction/date metadata which are common OCR noise at page bottom
            if (upper.Contains("DATE") || upper.Contains("EXPIRY") || upper.Contains("ISSUED") ||
                upper.Contains("TRANS") || upper.Contains("OCFION") || upper.Contains("HTTP"))
                return false;

            // Must contain a street/location keyword OR a house-number fraction (e.g. "11/13")
            // No trailing \b so OCR merges like "STREETASOKORO" still match.
            // Deliberately excludes bare digit-comma (e.g. fee amounts like "1,875.00")
            bool hasStreet = Regex.IsMatch(upper,
                @"\b(STREET|ROAD|AVENUE|CLOSE|CRESCENT|DRIVE|LANE|WAY|ESTATE|WAREHOUSE|APAPA)");

            // Tighten fraction: match \d/\d but ensure it's not the start/middle of a date
            bool hasFraction = Regex.IsMatch(text, @"\b\d{1,4}/\d{1,4}\b") && !DatePattern.IsMatch(text);

            return hasStreet || hasFraction;
        }

        private static string CollectAddressLines(string[] lines, int startIdx, string? firstLine)
        {
            var parts = new List<string>();
            int begin = startIdx;

            if (firstLine != null)
            {
                parts.Add(firstLine);
                begin = startIdx + 1;
            }
            else
            {
                parts.Add(lines[startIdx].Trim());
                begin = startIdx + 1;
            }

            // Collect continuation: city, state — but stop at labels/noise
            for (int j = begin; j < Math.Min(begin + 3, lines.Length); j++)
            {
                var line = lines[j].Trim();
                var upper = line.ToUpperInvariant();
                if (line.Length < 2) break;
                if (IsLikelyLabel(upper)) break;
                // Stop if the line contains a date or metadata keywords
                if (DatePattern.IsMatch(line) || upper.Contains("DATE") || upper.Contains("TRANS")) break;
                if (Regex.IsMatch(line, @"^\d{7,}$")) break;
                if (Regex.IsMatch(line, @"^\d{2}[/\-]")) break;
                // Stop at document headers or standalone vehicle-type lines (e.g. "TRUCK", "TRUCKE")
                if (upper.Contains("VEHICLE LIC") || upper.Contains("HACKNEY") ||
                    upper.Contains("PERMIT") || upper.Contains("REMOVE"))
                    break;
                // Use first 4 chars of each vehicle type as a prefix so OCR noise like
                // "TRUCR" / "TRIUCK" (garbled "TRUCK") still triggers a break.
                if (KnownVehicleTypes.Any(t =>
                        t.Length >= 3 &&
                        upper.StartsWith(t[..Math.Min(4, t.Length)].ToUpperInvariant())))
                    break;
                parts.Add(line);
            }

            return string.Join(", ", parts);
        }

        // ────────────────────────────────────────────────────────────────
        //  FEE EXTRACTION
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Returns the portion of rawBlob before the HACKNEY PERMIT section.
        /// On Lagos-format licenses, the hackney permit has its own "Licence Fee"
        /// and "SMS Fee" values that would otherwise contaminate extraction.
        /// </summary>
        private static string GetLeftPanelBlob(string rawBlob)
        {
            // Try cutting at various hackney markers
            string[] markers = ["HACKNEY", "HACKNEYPERM", "HACKNEYPER"];
            foreach (var marker in markers)
            {
                int idx = rawBlob.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                    return rawBlob[..idx];
            }

            // Also try cutting at the URL separator (common in Lagos licenses)
            int urlIdx = rawBlob.IndexOf("http://", StringComparison.OrdinalIgnoreCase);
            if (urlIdx > 0)
                return rawBlob[..urlIdx];

            return rawBlob;
        }

        private static string? ExtractFee(string rawBlob, string keyword)
        {
            // Find lines containing the keyword + "FEE", then grab the number.
            // Use multiple strategies to find the correct fee amount.

            // Strategy 1: number on the NEXT line after "keyword...Fee" label
            // This is the most reliable — the left panel typically has:
            //   License Fee
            //   N 6250       or      6250
            var nextLinePattern = keyword + @"[A-Z\s]*FEE\s*[:\.\s]*\n\s*[N₦#=\s]*(\d[\d,\.]+)";
            var m = Regex.Match(rawBlob, nextLinePattern, RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var val = CleanFeeValue(m.Groups[1].Value);
                if (val != null && !IsFeeNoise(rawBlob, m))
                    return val;
            }

            // Strategy 2: number on same line as label (e.g. "SMS Fee:200", "License Fee\n6250")
            var sameLinePattern = keyword + @"[A-Z\s]*FEE\s*[:\.\s]*[=N₦#\s\-]*[,.]?\s*(\d[\d,\.]+)";
            m = Regex.Match(rawBlob, sameLinePattern, RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var val = CleanFeeValue(m.Groups[1].Value);
                if (val != null && !IsFeeNoise(rawBlob, m))
                    return val;
            }

            return null;
        }

        /// <summary>
        /// Returns true if the matched number is actually part of "NNN fee for Radio/Transaction"
        /// rather than the actual fee amount.
        /// </summary>
        private static bool IsFeeNoise(string rawBlob, Match m)
        {
            // Check what follows the matched number — if it's "fee for" or "for Radio" etc.,
            // this is noise like "500 fee for Radio License" not the actual fee
            int afterIdx = m.Groups[1].Index + m.Groups[1].Length;
            if (afterIdx < rawBlob.Length)
            {
                var after = rawBlob[afterIdx..Math.Min(afterIdx + 30, rawBlob.Length)].TrimStart();
                if (Regex.IsMatch(after, @"^(fee\s+for|for\s+Radio|for\s+Trans)", RegexOptions.IgnoreCase))
                    return true;
            }
            return false;
        }

        private static string? CleanFeeValue(string raw)
        {
            var val = raw.Trim().TrimEnd('.');
            // Reject if it's clearly not a fee (too long = probably a phone/PIN)
            if (val.Replace(",", "").Replace(".", "").Length > 8) return null;
            if (val.Length == 0) return null;
            return val;
        }

        // ────────────────────────────────────────────────────────────────
        //  GENERIC HELPERS
        // ────────────────────────────────────────────────────────────────

        private static string? FirstMatch(string blob, params string[] patterns)
        {
            foreach (var pattern in patterns)
            {
                var m = Regex.Match(blob, pattern, RegexOptions.IgnoreCase);
                if (m.Success && m.Groups.Count > 1)
                {
                    var val = m.Groups[1].Value.Trim();
                    if (val.Length > 0)
                        return val;
                }
            }
            return null;
        }

        private static string? LastMatch(string blob, params string[] patterns)
        {
            string? last = null;
            foreach (var pattern in patterns)
            {
                foreach (Match m in Regex.Matches(blob, pattern, RegexOptions.IgnoreCase))
                {
                    if (m.Groups.Count > 1)
                    {
                        var val = m.Groups[1].Value.Trim();
                        if (val.Length > 0)
                            last = val;
                    }
                }
            }
            return last;
        }

        private static readonly Regex DateLikeRx = new(
            @"^(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)[\-\/\s]?\d{2,4}$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string? NormalizeEngineNumber(string? text, string? chassisNumber = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            var upper = text.Trim().ToUpperInvariant();
            if (upper is "NIL" or "N/A" or "NA") return "NIL";
            if (upper.StartsWith("NIL") || upper.StartsWith("NA/"))
                return "NIL";

            // Strip glued label-tail fragments (e.g. "ER821042…" from "Numb**er**821042…")
            // Only strip when followed by a digit so legitimate codes like "ERG12345" are kept.
            var stripped = Regex.Replace(upper,
                @"^(?:UMBER|MBER|BER|ER|NE|INE|GINE|NGINE)(?=\d)", "");
            if (stripped.Length >= 4 && stripped != upper)
                upper = stripped;

            if (upper.Length < 4 || upper.Length > 25) return null;
            if (!Regex.IsMatch(upper, @"^[A-Z0-9\-]+$")) return null;
            if (!upper.Any(char.IsDigit)) return null;
            if (IsLikelyLabel(upper) || DateLikeRx.IsMatch(upper)) return null;
            if (Regex.IsMatch(upper, @"^(REMOVE|PORTION|CHASS)", RegexOptions.IgnoreCase)) return null;

            var normalized = NormalizeOcrChars(upper).ToUpperInvariant();
            if (normalized.Length == 17 && IsValidVin(normalized))
                return null;

            // Reject values starting with common VIN manufacturer prefixes
            if (Regex.IsMatch(normalized, @"^(WJM|JMM|XLR|ZCF|VF6|WDB)", RegexOptions.IgnoreCase))
                return null;

            // Reject near-VIN strings (15-17 chars with VIN-like composition)
            if (normalized.Length >= 15 && normalized.Length <= 17
                && normalized.Any(char.IsLetter) && normalized.Any(char.IsDigit)
                && !Regex.IsMatch(normalized, @"^(?:FIAT|FEAT|F4AE)", RegexOptions.IgnoreCase))
                return null;

            if (!string.IsNullOrWhiteSpace(chassisNumber))
            {
                var chassis = NormalizeOcrChars(chassisNumber).ToUpperInvariant();
                if (chassis.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains(chassis, StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            return upper;
        }

        private static bool IsLikelyLabel(string text)
        {
            var upper = text.ToUpperInvariant().Trim();
            return LabelPrefixes.Any(l => upper.StartsWith(l));
        }

        private static string CleanName(string name)
        {
            return Regex.Replace(name.Trim(), @"\s+", " ");
        }

        private static string CapitalizeFirst(string word)
        {
            if (string.IsNullOrEmpty(word)) return word;
            return char.ToUpper(word[0]) + word[1..].ToLower();
        }

        // ────────────────────────────────────────────────────────────────
        //  SPATIAL EXTRACTION
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Finds a label region matching any of <paramref name="labelKeywords"/>, then
        /// returns the nearest neighbor region to its right (horizontal layout) or below
        /// (vertical layout) whose text passes <paramref name="validator"/>.
        /// </summary>
        private string? ExtractFieldSpatially(
            PaddleOcrResultRegion[] zoneRegions,
            string[] labelKeywords,
            Func<string, bool>? validator,
            bool searchRight,
            bool searchBelow,
            float yTolerance = 30f,
            float xTolerance = 80f)
        {
            static string Normalise(string s) =>
                Regex.Replace(s.ToUpperInvariant(), @"[\s\.\:\-/\\']", "");

            var normKeywords = labelKeywords.Select(Normalise).ToArray();

            var labelRegions = zoneRegions
                .Select((r, i) => (r, i))
                .Where(x => normKeywords.Any(k => Normalise(x.r.Text).Contains(k)))
                .ToList();

            if (labelRegions.Count == 0) return null;

            foreach (var (label, labelIdx) in labelRegions)
            {
                var lc = label.Rect.Center;

                var candidates = zoneRegions
                    .Select((r, i) => (r, i))
                    .Where(x =>
                    {
                        if (x.i == labelIdx) return false;
                        var rc = x.r.Rect.Center;
                        bool rightOk = searchRight  && rc.X > lc.X && Math.Abs(rc.Y - lc.Y) < yTolerance;
                        bool belowOk = searchBelow  && rc.Y > lc.Y && Math.Abs(rc.X - lc.X) < xTolerance;
                        return rightOk || belowOk;
                    })
                    .OrderBy(x =>
                    {
                        float dx = x.r.Rect.Center.X - lc.X;
                        float dy = x.r.Rect.Center.Y - lc.Y;
                        return Math.Sqrt(dx * dx + dy * dy);
                    })
                    .ToList();

                foreach (var (candidate, _) in candidates)
                {
                    var text = candidate.Text.Trim();
                    if (string.IsNullOrEmpty(text) || IsLikelyLabel(text)) continue;
                    if (validator == null || validator(text))
                    {
                        _logger.LogInformation(
                            "Spatial: '{Label}' ({Lx:F0},{Ly:F0}) → '{Value}'",
                            label.Text, lc.X, lc.Y, text);
                        return text;
                    }
                }
            }

            return null;
        }

        // ── Spatial validators ──

        private static bool IsRegistrationNumber(string text) =>
            NormalizeRegistrationNumber(text) != null;

        private static bool IsChassisNumber(string text)
        {
            var t = NormalizeOcrChars(text.Trim());
            return t.Length == 17 && t.All(char.IsLetterOrDigit)
                   && t.Any(char.IsLetter) && t.Any(char.IsDigit)
                   && t.Count(char.IsDigit) < 14;
        }

        private static bool IsEngineNumber(string text)
        {
            return NormalizeEngineNumber(text) != null;
        }

        private static bool IsPhoneNumber(string text) =>
            Regex.IsMatch(text.Trim(), @"^\d{7,15}$");

        private static bool IsEvregNumber(string text)
        {
            var t = text.Trim().ToUpperInvariant();
            return t.Length >= 8 && t.Length <= 20
                   && char.IsLetter(t[0]) && char.IsLetter(t[1])
                   && t.All(char.IsLetterOrDigit);
        }
    }
}