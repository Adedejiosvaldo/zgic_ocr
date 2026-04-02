// using OpenCvSharp;
// using Sdcb.PaddleOCR;
// using Sdcb.PaddleOCR.Models;
// using Sdcb.PaddleOCR.Models.Online;
// using Sdcb.PaddleInference;
// using System;
// using System.Collections.Generic;
// using System.IO;
// using System.Linq;
// using System.Text;
// using System.Text.RegularExpressions;
// using System.Threading.Tasks;
// using Microsoft.Extensions.Logging;
// using PDFtoImage;

// namespace ZGIC_OCR.Services
// {
//     public class VehicleLicenseResult
//     {
//         public int Page { get; set; }
//         public string? OwnerName { get; set; }
//         public string? Address { get; set; }
//         public string? FileNumber { get; set; }
//         public string? RegistrationNumber { get; set; }
//         public string? EngineNumber { get; set; }
//         public string? ChassisNumber { get; set; }
//         public string? VehicleMake { get; set; }
//         public string? VehicleType { get; set; }
//         public string? Colour { get; set; }
//         public string? Contact { get; set; }
//         public string? EngineCapacity { get; set; }
//         public string? LicenseFee { get; set; }
//         public string? SmsRenewalFee { get; set; }
//         public string? NetWeight { get; set; }
//         public string? WeightOfLoadToCarry { get; set; }
//         public string? NumberOfPersonsToCarry { get; set; }
//         public string? EVregNumber { get; set; }
//         public string? DateIssued { get; set; }
//         public string? ExpiryDate { get; set; }
//         public string? OldRegNumber { get; set; }
//         public string? RawText { get; set; }
//         public float Confidence { get; set; }
//     }

//     public interface IOcrService
//     {
//         Task<VehicleLicenseResult> ExtractVehicleLicenseAsync(byte[] imageBytes);
//         Task<List<VehicleLicenseResult>> ExtractVehicleLicensesFromPdfAsync(byte[] pdfBytes);
//     }

//     public class OcrService : IOcrService
//     {
//         private readonly ILogger<OcrService> _logger;
//         private static FullOcrModel? _model;
//         private static readonly SemaphoreSlim _modelLock = new(1, 1);
//         private static readonly SemaphoreSlim _ocrLock = new(1, 1);

//         // Increased from 1024 — vehicle licenses have small text that needs
//         // higher resolution for accurate OCR
//         private const int MaxImageDimension = 2048;

//         public OcrService(ILogger<OcrService> logger)
//         {
//             _logger = logger;
//         }

//         private async Task<FullOcrModel> GetModelAsync()
//         {
//             if (_model != null) return _model;

//             await _modelLock.WaitAsync();
//             try
//             {
//                 if (_model != null) return _model;

//                 _logger.LogInformation("Downloading PaddleOCR English model (first run only)...");
//                 _model = await OnlineFullModels.EnglishV4.DownloadAsync();
//                 _logger.LogInformation("PaddleOCR model ready.");
//                 return _model;
//             }
//             finally
//             {
//                 _modelLock.Release();
//             }
//         }

//         public async Task<VehicleLicenseResult> ExtractVehicleLicenseAsync(byte[] imageBytes)
//         {
//             var model = await GetModelAsync();

//             await _ocrLock.WaitAsync();
//             try
//             {
//                 return await Task.Run(() =>
//                 {
//                     using var engine = new PaddleOcrAll(model, PaddleDevice.Mkldnn())
//                     {
//                         AllowRotateDetection = true,
//                         Enable180Classification = false,
//                     };

//                     var (text, confidence, regions) = RunOcrOnImage(engine, imageBytes);
//                     return ParseVehicleLicense(text, confidence, 1, regions);
//                 });
//             }
//             catch (Exception e)
//             {
//                 _logger.LogError(e, "PaddleOCR processing failed");
//                 throw;
//             }
//             finally
//             {
//                 _ocrLock.Release();
//             }
//         }

//         public async Task<List<VehicleLicenseResult>> ExtractVehicleLicensesFromPdfAsync(byte[] pdfBytes)
//         {
//             var model = await GetModelAsync();

//             await _ocrLock.WaitAsync();
//             try
//             {
//                 return await Task.Run(() =>
//                 {
//                     using var engine = new PaddleOcrAll(model, PaddleDevice.Mkldnn())
//                     {
//                         AllowRotateDetection = true,
//                         Enable180Classification = false,
//                     };

//                     var results = new List<VehicleLicenseResult>();

//                     int pageCount;
//                     using (var countStream = new MemoryStream(pdfBytes))
//                         pageCount = Conversion.GetPageCount(countStream);

                        
//                     _logger.LogInformation("PDF has {PageCount} pages", pageCount);

//                     for (int page = 0; page < pageCount; page++)
//                     {
//                         _logger.LogInformation("Processing PDF page {Page}/{Total}", page + 1, pageCount);

//                         try
//                         {
//                             byte[] pngBytes;
//                             using (var pdfStream = new MemoryStream(pdfBytes))
//                             using (var pngStream = new MemoryStream())
//                             {
//                                 Conversion.SavePng(pngStream, pdfStream, (Index)page, leaveOpen: false, password: null, new RenderOptions(Dpi: 200));
//                                 pngBytes = pngStream.ToArray();
//                             }

//                             // Skip blank/tiny pages that crash native OCR
//                             if (pngBytes.Length < 1000)
//                             {
//                                 _logger.LogWarning("Page {Page} appears blank, skipping", page + 1);
//                                 continue;
//                             }

//                             var (text, confidence, regions) = RunOcrOnImage(engine, pngBytes);
//                             var result = ParseVehicleLicense(text, confidence, page + 1, regions);
//                             results.Add(result);
//                         }
//                         catch (Exception ex)
//                         {
//                             _logger.LogWarning(ex, "Failed to process PDF page {Page}, skipping", page + 1);
//                             results.Add(new VehicleLicenseResult
//                             {
//                                 Page = page + 1,
//                                 RawText = $"[Error processing page: {ex.Message}]",
//                                 Confidence = 0f
//                             });
//                         }
//                     }

//                     return results;
//                 });
//             }
//             catch (Exception e)
//             {
//                 _logger.LogError(e, "PDF OCR processing failed");
//                 throw;
//             }
//             finally
//             {
//                 _ocrLock.Release();
//             }
//         }

//         private (string Text, float Confidence, PaddleOcrResultRegion[] Regions) RunOcrOnImage(PaddleOcrAll engine, byte[] imageBytes)
//         {
//             using var src = Cv2.ImDecode(imageBytes, ImreadModes.Color);

//             if (src.Empty() || src.Width < 10 || src.Height < 10)
//             {
//                 _logger.LogWarning("Decoded image is empty or too small ({W}x{H}), skipping OCR", src.Width, src.Height);
//                 return ("", 0f, Array.Empty<PaddleOcrResultRegion>());
//             }

//             Mat input = src;
//             Mat? resized = null;
//             int maxDim = Math.Max(src.Width, src.Height);
//             if (maxDim > MaxImageDimension)
//             {
//                 double scale = (double)MaxImageDimension / maxDim;
//                 resized = new Mat();
//                 Cv2.Resize(src, resized, new Size(0, 0), scale, scale);
//                 input = resized;
//             }

//             try
//             {
//                 var result = engine.Run(input);

//                 foreach (var region in result.Regions)
//                 {
//                     _logger.LogInformation("Region: '{Text}' (score: {Score:F2})", region.Text, region.Score);
//                 }

//                 float avgConfidence = result.Regions.Length > 0
//                     ? result.Regions.Average(r => r.Score)
//                     : 0f;
//                 if (float.IsNaN(avgConfidence) || float.IsInfinity(avgConfidence))
//                     avgConfidence = 0f;

//                 return (result.Text, avgConfidence, result.Regions);
//             }
//             finally
//             {
//                 resized?.Dispose();
//             }
//         }

//         // ────────────────────────────────────────────────────────────────
//         //  KNOWN-VALUE DICTIONARIES
//         // ────────────────────────────────────────────────────────────────

//         private static readonly HashSet<string> KnownColours = new(StringComparer.OrdinalIgnoreCase)
//         {
//             "White", "Red", "Blue", "Yellow", "Black", "Green", "Grey", "Gray",
//             "Silver", "Brown", "Orange", "Purple", "Cream", "Gold", "Maroon",
//             "Beige", "Wine", "Custom", "Ash"
//         };

//         private static readonly HashSet<string> KnownMakes = new(StringComparer.OrdinalIgnoreCase)
//         {
//             "DAF", "Toyota", "Honda", "Mercedes", "BMW", "Nissan", "Ford",
//             "Hyundai", "Kia", "Volkswagen", "Peugeot", "Mitsubishi", "Isuzu",
//             "MAN", "Volvo", "Scania", "Iveco", "Hino", "Fiat", "Renault",
//             "Mazda", "Suzuki", "Lexus", "Audi", "Jeep", "Land", "Range",
//             "Innoson", "Tata", "Ashok", "Sinotruck", "Sinotruk", "Changan",
//             "JAC", "Foton", "Shacman", "XCMG", "Dongfeng", "Mack", "Kenworth",
//             "Freightliner", "International", "Peterbilt", "Caterpillar"
//         };

//         private static readonly HashSet<string> KnownVehicleTypes = new(StringComparer.OrdinalIgnoreCase)
//         {
//             "Truck", "Saloon", "SUV", "Bus", "Van", "Pickup", "Sedan",
//             "Minibus", "Coaster", "Trailer", "Tanker", "Tipper", "Ambulance",
//             "Motorcycle", "Tricycle", "Taxi"
//         };

//         // Labels/noise that should never be captured as a field value
//         private static readonly string[] LabelPrefixes = [
//             "OWNER", "ADDRESS", "ADORESS", "AODRESS", "FILE", "REGISTRATION",
//             "ENGINE", "CHASSIS", "CHASIS", "VEHICLE", "COLOUR", "COLOR",
//             "CONTACT", "CAPACITY", "LICENSE", "LICENCE", "NET WEIGHT",
//             "WEIGHT OF", "NO. OF", "NO.OF", "DATE ISSUED", "EXPIRY",
//             "OLD REG", "OLD VEHICLE", "ISSUING", "AUTHORISING", "OFFICER",
//             "SMS RENEWAL", "PRIVATE", "COMMERCIAL", "VEHICLELICEN",
//             "REMOVE THIS", "HACKNEY", "TRANSACTION", "STATE", "LAGOS",
//             "PORTION", "GOVTNUM", "GOVT", "PIN", "REG.NUM", "REG NUM"
//         ];

//         // Nigerian registration number: 2-3 letter state code + optional OCR-error letter + 1-3 digits
//         // + optional OCR-error letter + 2 letter suffix. Requires at least one digit to exclude
//         // common English words (VEHICLE, LICENSE, PORTION etc. which are 7-8 all-letter chars).
//         // Examples: FST891YK, SMK310YJ, KUJ01EQ, KUJO1EQ (O = OCR error for 0)
//         private static readonly Regex RegNumberPattern = new(
//             @"\b([A-Z]{2,3}[A-Z]?\d{1,3}[A-Z]?[A-Z]{2})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

//         // VIN/Chassis: 17 alphanumeric characters — IgnoreCase handles OCR lowercase errors
//         private static readonly Regex VinPattern = new(
//             @"\b([A-Za-z0-9]{17})\b", RegexOptions.Compiled);

//         // Date: dd/mm/yyyy, dd-mm-yyyy, OR ISO yyyy-mm-dd / yyyy/mm/dd
//         private static readonly Regex DatePattern = new(
//             @"(\d{4}[/\-]\d{1,2}[/\-]\d{1,2}|\d{1,2}[/\-]\d{1,2}[/\-]\d{4})", RegexOptions.Compiled);

//         // ────────────────────────────────────────────────────────────────
//         //  PARSER — VALUE-FIRST APPROACH
//         // ────────────────────────────────────────────────────────────────

//         private VehicleLicenseResult ParseVehicleLicense(string rawText, float confidence, int page,
//             PaddleOcrResultRegion[]? regions = null)
//         {
//             var result = new VehicleLicenseResult
//             {
//                 Page = page,
//                 RawText = rawText.Trim(),
//                 Confidence = confidence
//             };

//             var lines = rawText.Replace("\r", "")
//                                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
//                                .Select(l => l.Trim())
//                                .Where(l => l.Length > 0)
//                                .ToArray();

//             var rawBlob = string.Join("\n", lines);

//             // ── Spatial zone split ──
//             // Each license page has two zones: left receipt (vertical layout) and
//             // right main license (horizontal table layout). Split by median X so each
//             // field is extracted from the authoritative zone.
//             PaddleOcrResultRegion[]? leftZone = null;
//             PaddleOcrResultRegion[]? rightZone = null;
//             if (regions is { Length: > 0 })
//             {
//                 float midX = regions.Average(r => r.Rect.Center.X);
//                 leftZone  = regions.Where(r => r.Rect.Center.X <  midX).ToArray();
//                 rightZone = regions.Where(r => r.Rect.Center.X >= midX).ToArray();
//             }

//             // ── Pass 1: Format-based extraction ──

//             result.RegistrationNumber =
//                 (rightZone != null
//                     ? ExtractFieldSpatially(rightZone,
//                         ["VEHICLE REG", "REG.NO", "REG NO", "REG NUMBER"],
//                         IsRegistrationNumber, searchRight: true, searchBelow: false)
//                     : null)
//                 ?? ExtractRegistrationNumber(rawBlob);

//             result.ChassisNumber =
//                 (rightZone != null
//                     ? ExtractFieldSpatially(rightZone,
//                         ["CHASIS", "CHASSIS"],
//                         IsChassisNumber, searchRight: true, searchBelow: false)
//                     : null)
//                 ?? ExtractChassisNumber(rawBlob);

//             result.FileNumber = ExtractFileNumber(rawBlob);

//             result.EngineNumber =
//                 (rightZone != null
//                     ? ExtractFieldSpatially(rightZone,
//                         ["ENGINE NO", "ENGINE NUMBER"],
//                         IsEngineNumber, searchRight: true, searchBelow: false)
//                     : null)
//                 ?? ExtractEngineNumber(lines);

//             ExtractDates(rawBlob, lines, result);

//             // ── Pass 2: Dictionary-based extraction ──

//             result.Colour = ExtractFromDictionary(lines, KnownColours);
//             result.VehicleMake = ExtractVehicleMake(lines);

//             result.VehicleType =
//                 (rightZone != null
//                     ? ExtractFieldSpatially(rightZone,
//                         ["VEHICLE TYPE", "TYPE"],
//                         t => Regex.Split(t, @"[\s,]+").Any(w => KnownVehicleTypes.Contains(w)),
//                         searchRight: true, searchBelow: false)
//                     : null)
//                 ?? ExtractFromDictionary(lines, KnownVehicleTypes);

//             // ── Pass 3: Positional extraction ──

//             result.OwnerName =
//                 (leftZone != null
//                     ? ExtractFieldSpatially(leftZone,
//                         ["OWNER", "OWNERS NAME", "OWNERS"],
//                         IsValidName, searchRight: false, searchBelow: true)
//                     : null)
//                 ?? ExtractOwnerName(lines);

//             result.Address = ExtractAddress(lines);

//             // ── Pass 4: Label-based (relaxed) for remaining fields ──

//             result.Contact =
//                 (rightZone != null
//                     ? ExtractFieldSpatially(rightZone,
//                         ["CONTACT"],
//                         IsPhoneNumber, searchRight: true, searchBelow: false)
//                     : null)
//                 ?? FirstMatch(rawBlob,
//                     @"CONTACT\s*[:\s]*\n?\s*(\d{7,15})",
//                     @"\b(0\d{10})\b");
//             result.Contact = result.Contact?.Replace(" ", "").Replace("-", "");

//             result.EngineCapacity = FirstMatch(rawBlob,
//                 @"ENGINE\s*CAPACITY\s*[:\.\s]*(\d+\.\d+[\-–]\d+(?:\.\d+)?)",
//                 @"(?:Btw|BTW)\s*([\d\.]+\s*[\-–]\s*[\d\.]+)",
//                 @"[Cc]apacity\s*[:\.\s]*(\d+\.\d+[\-–]\d+(?:\.\d+)?)");

//             result.LicenseFee = ExtractFee(rawBlob, "LICEN");
//             result.SmsRenewalFee = ExtractFee(rawBlob, "SMS");

//             result.NetWeight = FirstMatch(rawBlob,
//                 @"NET\s*WEIGHT\s*[:\s]*(\d[\d,\.]+)");

//             result.WeightOfLoadToCarry = LastMatch(rawBlob,
//                 @"WEIGHT\s*(?:OF\s*)?LOAD\s*TO\s*CARRY\s*[:\s]*(\d[\d,\.]+)");

//             result.NumberOfPersonsToCarry = FirstMatch(rawBlob,
//                 @"NO\.?\s*OF\s*PERSON\s*S?\s*TO\s*CARRY\s*[:\s]*(\d+)");

//             result.EVregNumber =
//                 (leftZone != null
//                     ? ExtractFieldSpatially(leftZone,
//                         ["EVREG", "EVREGNO", "EVREGN"],
//                         IsEvregNumber, searchRight: false, searchBelow: true)
//                     : null)
//                 ?? FirstMatch(rawBlob,
//                     @"[Ee]?\s*V\s*REG\s*\.?\s*N?O?\.?\s*[:\s]*([A-Z]{2}\d{10,})");

//             // Old reg must look like a plate (alphanumeric code, not a plain English word)
//             result.OldRegNumber = FirstMatch(rawBlob,
//                 @"OLD\s*REG\.?\s*N?O?\.?\s*[:\s]+([A-Z]{2,4}[0-9][A-Z0-9]{1,5}[A-Z]{1,3})\b");

//             _logger.LogInformation("Page {Page}: Reg={Reg}, Owner={Owner}, Chassis={Chassis}",
//                 page, result.RegistrationNumber ?? "—", result.OwnerName ?? "—", result.ChassisNumber ?? "—");

//             return result;
//         }

//         // ────────────────────────────────────────────────────────────────
//         //  FORMAT-BASED EXTRACTORS
//         // ────────────────────────────────────────────────────────────────

//         private static string? ExtractRegistrationNumber(string rawBlob)
//         {
//             // Collect ALL matches of Nigerian reg format across the entire text
//             var matches = RegNumberPattern.Matches(rawBlob);
//             if (matches.Count == 0) return null;

//             // Count frequency — the real reg number appears multiple times (both panels)
//             var freq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
//             foreach (Match m in matches)
//             {
//                 var val = m.Groups[1].Value;
//                 freq[val] = freq.GetValueOrDefault(val) + 1;
//             }

//             // Return the most frequent match, normalized to uppercase
//             return freq.OrderByDescending(kv => kv.Value).First().Key.ToUpperInvariant();
//         }

//         private static string? ExtractChassisNumber(string rawBlob)
//         {
//             // VIN is exactly 17 alphanumeric characters
//             var matches = VinPattern.Matches(rawBlob);

//             // Filter: must not be all digits (that's a PIN or phone number)
//             // and must contain both letters and digits
//             var vins = new List<string>();
//             foreach (Match m in matches)
//             {
//                 var val = m.Groups[1].Value;
//                 bool hasLetters = val.Any(char.IsLetter);
//                 bool hasDigits = val.Any(char.IsDigit);
//                 // Exclude things that look like PINs (mostly digits)
//                 int digitCount = val.Count(char.IsDigit);
//                 if (hasLetters && hasDigits && digitCount < 14)
//                     vins.Add(val);
//             }

//             if (vins.Count == 0) return null;

//             // Pick the most frequent VIN (appears on both panels), normalize to uppercase
//             var freq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
//             foreach (var v in vins)
//                 freq[v.ToUpperInvariant()] = freq.GetValueOrDefault(v.ToUpperInvariant()) + 1;

//             return freq.OrderByDescending(kv => kv.Value).First().Key;
//         }

//         private static string? ExtractFileNumber(string rawBlob)
//         {
//             // File numbers are 5-8 digits near a "File" keyword.
//             // Handle OCR typo "Fite" and cases where a PIN line intervenes before the number.
//             return FirstMatch(rawBlob,
//                 // Direct: label immediately followed by digits (handles "File Number\n10319097")
//                 @"F[Ii][Ll]?[Ee]\s*N(?:UMBER|O\.?|OMBE)\s*[:\.\s]*(\d{5,8})\b",
//                 // One intervening line (e.g. "File Number\nPIN85...\n6405854")
//                 @"F[Ii][Ll]?[Ee]\s*N\w*\s*\n[^\n]+\n\s*(\d{5,8})\b",
//                 // Compact: "FileNumber\n10319097" or single-word label variation
//                 @"F[Ii][Ll]?[Ee]\s*N\w*\s*\n\s*(\d{5,8})\b");
//         }

//         private static string? ExtractEngineNumber(string[] lines)
//         {
//             for (int i = 0; i < lines.Length; i++)
//             {
//                 var upper = lines[i].ToUpperInvariant();
//                 if (!upper.Contains("ENGINE") || !Regex.IsMatch(upper, @"N(?:UMBE?R?|UMCE|UMBE|IL)"))
//                     continue;

//                 // NIL anywhere on the same line (covers "Engine NumberNIL" glued together)
//                 if (Regex.IsMatch(lines[i], @"NIL\b|N/A\b", RegexOptions.IgnoreCase))
//                     return "NIL";

//                 // Same-line value: use \b after label name so the regex cannot backtrack
//                 // through the label word and accidentally capture its tail (e.g. "mber").
//                 // Requires at least one explicit separator (:, ., or space) before the value.
//                 var m = Regex.Match(lines[i],
//                     @"ENGINE\s*N[A-Z]*\b\s*[:\.\s]+([A-Z0-9\-]{4,})",
//                     RegexOptions.IgnoreCase);
//                 if (m.Success)
//                 {
//                     var val = m.Groups[1].Value.ToUpperInvariant();
//                     if (val.StartsWith("NIL") || val.StartsWith("NA")) return "NIL";
//                     if (!IsLikelyLabel(val) && !Regex.IsMatch(val, @"^(REMOVE|PORTION|CHASS|XLR)", RegexOptions.IgnoreCase))
//                         return val;
//                 }

//                 // Scan next 3 lines — prioritize NIL before looking for an actual value,
//                 // because "Engine Number\n<fragment>\nNIL" is common in these documents.
//                 bool nilFound = false;
//                 for (int j = i + 1; j < Math.Min(i + 4, lines.Length); j++)
//                 {
//                     if (Regex.IsMatch(lines[j].Trim(), @"^N[AI]L$", RegexOptions.IgnoreCase))
//                     { nilFound = true; break; }
//                 }
//                 if (nilFound) return "NIL";

//                 // Look for an actual engine number: purely alphanumeric/dash, 4-16 chars,
//                 // must contain at least one digit (pure-letter strings are garbled OCR noise).
//                 for (int j = i + 1; j < Math.Min(i + 4, lines.Length); j++)
//                 {
//                     var next = lines[j].Trim();
//                     if (next.Length < 4 || next.Length > 16) continue;
//                     if (!Regex.IsMatch(next, @"^[A-Z0-9\-]+$")) continue; // case-sensitive: rejects lowercase fragments
//                     if (next.Length == 17) continue;           // chassis length — skip
//                     if (IsLikelyLabel(next)) continue;
//                     if (!next.Any(char.IsDigit)) continue;     // pure-letter lines are noise
//                     return next;
//                 }

//                 return null;
//             }
//             return null;
//         }

//         private static void ExtractDates(string rawBlob, string[] lines, VehicleLicenseResult result)
//         {
//             const string dateRx = @"(\d{4}[/\-]\d{1,2}[/\-]\d{1,2}|\d{1,2}[/\-]\d{1,2}[/\-]\d{4})";

//             // Strategy 1: Label-based (handles merged text like "Issued15/11/2024" and ISO "2026-03-10")
//             result.DateIssued = FirstMatch(rawBlob,
//                 @"DATE\s*ISS?UE[D ]?\s*[:\.\s]*" + dateRx,
//                 @"ISS?UE[D ]?\s*[:\.\s]*" + dateRx,
//                 @"[Dd]ate\s*[Ii](?:ss?ue|496e)[d ]?\s*[:\.\s]*" + dateRx);

//             result.ExpiryDate = FirstMatch(rawBlob,
//                 @"EXPIRY\s*DATE\s*[:\.\s]*" + dateRx,
//                 @"EXP(?:IRY|[IC]RY)\s*[Dd]?\s*[Aa]?[Tt]?[Ee]?\s*[:\.\s]*" + dateRx,
//                 @"[Ee]xp\w*[Dd]ate\s*[:\.\s]*" + dateRx);

//             // Strategy 2: If either is still null, collect all dates and disambiguate
//             if (result.DateIssued == null || result.ExpiryDate == null)
//             {
//                 var allDates = DatePattern.Matches(rawBlob)
//                     .Select(m => m.Groups[1].Value)
//                     .Distinct()
//                     .Select(d => (text: d, parsed: TryParseDate(d)))
//                     .Where(d => d.parsed.HasValue)
//                     .OrderBy(d => d.parsed!.Value)
//                     .ToList();

//                 if (allDates.Count >= 2)
//                 {
//                     var earliest = allDates.First();
//                     var latest = allDates.Last();

//                     // Only assign if the dates are different (issued < expiry)
//                     if (earliest.parsed != latest.parsed)
//                     {
//                         result.DateIssued ??= earliest.text;
//                         result.ExpiryDate ??= latest.text;
//                     }
//                 }
//                 else if (allDates.Count == 1)
//                 {
//                     // Single date — try to guess from context
//                     result.DateIssued ??= allDates[0].text;
//                 }
//             }
//         }

//         private static DateTime? TryParseDate(string text)
//         {
//             string[] formats = ["d/M/yyyy", "dd/MM/yyyy", "d-M-yyyy", "dd-MM-yyyy",
//                                 "yyyy-MM-dd", "yyyy/MM/dd", "d/MMM/yyyy", "dd/MMM/yyyy"];
//             if (DateTime.TryParseExact(text, formats,
//                 System.Globalization.CultureInfo.InvariantCulture,
//                 System.Globalization.DateTimeStyles.None, out var dt))
//                 return dt;
//             return null;
//         }

//         // ────────────────────────────────────────────────────────────────
//         //  DICTIONARY-BASED EXTRACTORS
//         // ────────────────────────────────────────────────────────────────

//         private static string? ExtractFromDictionary(string[] lines, HashSet<string> dictionary)
//         {
//             // Scan all lines for an exact word match from the dictionary
//             foreach (var line in lines)
//             {
//                 // Split into words and check each
//                 var words = Regex.Split(line, @"[\s:,;\.]+");
//                 foreach (var word in words)
//                 {
//                     if (word.Length >= 2 && dictionary.Contains(word))
//                         return CapitalizeFirst(word);
//                 }
//             }
//             return null;
//         }

//         private static string? ExtractVehicleMake(string[] lines)
//         {
//             // First try: find a known make near "Vehicle Make" label
//             for (int i = 0; i < lines.Length; i++)
//             {
//                 var upper = lines[i].ToUpperInvariant();
//                 if (!upper.Contains("MAKE")) continue;

//                 // Check same line for known make
//                 var words = Regex.Split(lines[i], @"[\s:,;\.]+");
//                 foreach (var word in words)
//                 {
//                     if (KnownMakes.Contains(word))
//                         return word.ToUpperInvariant();
//                 }

//                 // Check next 2 lines
//                 for (int j = i + 1; j < Math.Min(i + 3, lines.Length); j++)
//                 {
//                     var nextWords = Regex.Split(lines[j], @"[\s:,;\.]+");
//                     foreach (var word in nextWords)
//                     {
//                         if (KnownMakes.Contains(word))
//                             return word.ToUpperInvariant();
//                     }
//                 }
//             }

//             // Fallback: scan all lines for any known make
//             return ExtractFromDictionary(lines, KnownMakes)?.ToUpperInvariant();
//         }

//         // ────────────────────────────────────────────────────────────────
//         //  POSITIONAL EXTRACTORS
//         // ────────────────────────────────────────────────────────────────

//         private static string? ExtractOwnerName(string[] lines)
//         {
//             // Find first "Owner's Name" label
//             int labelIdx = -1;
//             for (int i = 0; i < lines.Length; i++)
//             {
//                 var upper = lines[i].ToUpperInvariant();
//                 if (upper.Contains("OWNER") && (upper.Contains("NAME") || upper.Contains("NAM")))
//                 {
//                     // Check for inline value: "Owner's Name: Mr.Fouani Nig Ltd"
//                     var m = Regex.Match(lines[i], @"(?:OWNER'?S?\.?\s*N\w*\s*[:\.]?\s*)(.+)", RegexOptions.IgnoreCase);
//                     if (m.Success)
//                     {
//                         var inline = m.Groups[1].Value.Trim();
//                         if (inline.Length > 2 && IsValidName(inline))
//                             return CleanName(inline);
//                     }
//                     labelIdx = i;
//                     break;
//                 }
//             }

//             if (labelIdx < 0) return null;

//             // Collect all valid name candidates in the next few lines
//             // Prefer multi-word names over single-word all-caps tokens (which are often OCR noise)
//             string? singleWordFallback = null;
//             for (int i = labelIdx + 1; i < Math.Min(labelIdx + 5, lines.Length); i++)
//             {
//                 var candidate = lines[i].Trim();
//                 if (candidate.Length < 3) continue;
//                 if (IsLikelyLabel(candidate)) break;
//                 if (!IsValidName(candidate)) continue;

//                 bool isMultiWord = candidate.Contains(' ') || candidate.Contains('.');
//                 if (isMultiWord)
//                     return CleanName(candidate);

//                 // Single word — keep as fallback but keep looking
//                 singleWordFallback ??= candidate;
//             }

//             return singleWordFallback != null ? CleanName(singleWordFallback) : null;
//         }

//         private static bool IsValidName(string text)
//         {
//             var upper = text.ToUpperInvariant().Trim();

//             // Reject known labels
//             if (IsLikelyLabel(upper)) return false;

//             // Reject if it contains "STATE", "LICENSE", "HACKNEY", "PERMIT", "PORTION"
//             string[] rejectWords = ["STATE", "LICENSE", "LICENCE", "HACKNEY", "PERMIT",
//                                     "PORTION", "VEHICLE LIC", "TRUCK", "RECEIPT"];
//             if (rejectWords.Any(w => upper.Contains(w))) return false;

//             // Must have at least 3 letters
//             int letterCount = text.Count(char.IsLetter);
//             return letterCount >= 3;
//         }

//         private static string? ExtractAddress(string[] lines)
//         {
//             // Find first "Address" label, then collect the next line that looks like a street address
//             int labelIdx = -1;
//             for (int i = 0; i < lines.Length; i++)
//             {
//                 var upper = lines[i].ToUpperInvariant();
//                 if (Regex.IsMatch(upper, @"^A[DO]*R?E?S{1,2}\.?[:\.]?$") ||
//                     upper == "ADDRESS:" || upper == "ADDRESS" || upper == "ADDRESS.")
//                 {
//                     labelIdx = i;
//                     break;
//                 }
//                 // "Address: 11/13..." inline
//                 var m = Regex.Match(lines[i], @"^A[Dd][Dd]?[Rr]?[Ee]?[Ss]{1,2}\.?\s*[:\.\s]\s*(.+)", RegexOptions.IgnoreCase);
//                 if (m.Success)
//                 {
//                     var val = m.Groups[1].Value.Trim();
//                     if (IsAddressLike(val))
//                     {
//                         labelIdx = i;
//                         return CollectAddressLines(lines, labelIdx, val);
//                     }
//                 }
//             }

//             if (labelIdx >= 0)
//             {
//                 // Scan next lines for address content
//                 for (int i = labelIdx + 1; i < Math.Min(labelIdx + 6, lines.Length); i++)
//                 {
//                     var line = lines[i].Trim();
//                     if (line.Length < 3) continue;
//                     if (IsAddressLike(line))
//                         return CollectAddressLines(lines, i, null);
//                 }
//             }

//             // Fallback: find first line with street keywords
//             for (int i = 0; i < lines.Length; i++)
//             {
//                 if (IsAddressLike(lines[i]))
//                     return CollectAddressLines(lines, i, null);
//             }

//             return null;
//         }

//         private static bool IsAddressLike(string text)
//         {
//             var upper = text.ToUpperInvariant();
//             // Must contain a street/location keyword OR a house-number fraction (e.g. "11/13")
//             // No trailing \b so OCR merges like "STREETASOKORO" still match.
//             // Deliberately excludes bare digit-comma (e.g. fee amounts like "1,875.00")
//             return Regex.IsMatch(upper,
//                 @"\b(STREET|ROAD|AVENUE|CLOSE|CRESCENT|DRIVE|LANE|WAY|ESTATE|WAREHOUSE|APAPA)") ||
//                    Regex.IsMatch(text, @"\b\d{1,4}/\d{1,4}\b");
//         }

//         private static string CollectAddressLines(string[] lines, int startIdx, string? firstLine)
//         {
//             var parts = new List<string>();
//             int begin = startIdx;

//             if (firstLine != null)
//             {
//                 parts.Add(firstLine);
//                 begin = startIdx + 1;
//             }
//             else
//             {
//                 parts.Add(lines[startIdx].Trim());
//                 begin = startIdx + 1;
//             }

//             // Collect continuation: city, state — but stop at labels/noise
//             for (int j = begin; j < Math.Min(begin + 3, lines.Length); j++)
//             {
//                 var line = lines[j].Trim();
//                 var upper = line.ToUpperInvariant();
//                 if (line.Length < 2) break;
//                 if (IsLikelyLabel(upper)) break;
//                 if (Regex.IsMatch(line, @"^\d{7,}$")) break;
//                 if (Regex.IsMatch(line, @"^\d{2}[/\-]")) break;
//                 // Stop at document headers or standalone vehicle-type lines (e.g. "TRUCK", "TRUCKE")
//                 if (upper.Contains("VEHICLE LIC") || upper.Contains("HACKNEY") ||
//                     upper.Contains("PERMIT") || upper.Contains("REMOVE"))
//                     break;
//                 if (KnownVehicleTypes.Any(t => upper.StartsWith(t.ToUpperInvariant())))
//                     break;
//                 parts.Add(line);
//             }

//             return string.Join(", ", parts);
//         }

//         // ────────────────────────────────────────────────────────────────
//         //  FEE EXTRACTION
//         // ────────────────────────────────────────────────────────────────

//         private static string? ExtractFee(string rawBlob, string keyword)
//         {
//             // Find lines containing the keyword + "FEE", then grab the number
//             var pattern = keyword + @"[A-Z\s]*FEE\s*[:\.\s]*[=N₦#\s\-]*[,.]?\s*(\d[\d,\.]+)";
//             var m = Regex.Match(rawBlob, pattern, RegexOptions.IgnoreCase);
//             if (m.Success)
//             {
//                 var val = m.Groups[1].Value.Trim().TrimEnd('.');
//                 // Reject if it's clearly not a fee (too long = probably a phone/PIN)
//                 if (val.Replace(",", "").Replace(".", "").Length <= 8)
//                     return val;
//             }
//             return null;
//         }

//         // ────────────────────────────────────────────────────────────────
//         //  GENERIC HELPERS
//         // ────────────────────────────────────────────────────────────────

//         private static string? FirstMatch(string blob, params string[] patterns)
//         {
//             foreach (var pattern in patterns)
//             {
//                 var m = Regex.Match(blob, pattern, RegexOptions.IgnoreCase);
//                 if (m.Success && m.Groups.Count > 1)
//                 {
//                     var val = m.Groups[1].Value.Trim();
//                     if (val.Length > 0)
//                         return val;
//                 }
//             }
//             return null;
//         }

//         private static string? LastMatch(string blob, params string[] patterns)
//         {
//             string? last = null;
//             foreach (var pattern in patterns)
//             {
//                 foreach (Match m in Regex.Matches(blob, pattern, RegexOptions.IgnoreCase))
//                 {
//                     if (m.Groups.Count > 1)
//                     {
//                         var val = m.Groups[1].Value.Trim();
//                         if (val.Length > 0)
//                             last = val;
//                     }
//                 }
//             }
//             return last;
//         }

//         private static bool IsLikelyLabel(string text)
//         {
//             var upper = text.ToUpperInvariant().Trim();
//             return LabelPrefixes.Any(l => upper.StartsWith(l));
//         }

//         private static string CleanName(string name)
//         {
//             return Regex.Replace(name.Trim(), @"\s+", " ");
//         }

//         private static string CapitalizeFirst(string word)
//         {
//             if (string.IsNullOrEmpty(word)) return word;
//             return char.ToUpper(word[0]) + word[1..].ToLower();
//         }

//         // ────────────────────────────────────────────────────────────────
//         //  SPATIAL EXTRACTION
//         // ────────────────────────────────────────────────────────────────

//         /// <summary>
//         /// Finds a label region matching any of <paramref name="labelKeywords"/>, then
//         /// returns the nearest neighbor region to its right (horizontal layout) or below
//         /// (vertical layout) whose text passes <paramref name="validator"/>.
//         /// </summary>
//         private string? ExtractFieldSpatially(
//             PaddleOcrResultRegion[] zoneRegions,
//             string[] labelKeywords,
//             Func<string, bool>? validator,
//             bool searchRight,
//             bool searchBelow,
//             float yTolerance = 30f,
//             float xTolerance = 80f)
//         {
//             static string Normalise(string s) =>
//                 Regex.Replace(s.ToUpperInvariant(), @"[\s\.\:\-/\\']", "");

//             var normKeywords = labelKeywords.Select(Normalise).ToArray();

//             var labelRegions = zoneRegions
//                 .Select((r, i) => (r, i))
//                 .Where(x => normKeywords.Any(k => Normalise(x.r.Text).Contains(k)))
//                 .ToList();

//             if (labelRegions.Count == 0) return null;

//             foreach (var (label, labelIdx) in labelRegions)
//             {
//                 var lc = label.Rect.Center;

//                 var candidates = zoneRegions
//                     .Select((r, i) => (r, i))
//                     .Where(x =>
//                     {
//                         if (x.i == labelIdx) return false;
//                         var rc = x.r.Rect.Center;
//                         bool rightOk = searchRight  && rc.X > lc.X && Math.Abs(rc.Y - lc.Y) < yTolerance;
//                         bool belowOk = searchBelow  && rc.Y > lc.Y && Math.Abs(rc.X - lc.X) < xTolerance;
//                         return rightOk || belowOk;
//                     })
//                     .OrderBy(x =>
//                     {
//                         float dx = x.r.Rect.Center.X - lc.X;
//                         float dy = x.r.Rect.Center.Y - lc.Y;
//                         return Math.Sqrt(dx * dx + dy * dy);
//                     })
//                     .ToList();

//                 foreach (var (candidate, _) in candidates)
//                 {
//                     var text = candidate.Text.Trim();
//                     if (string.IsNullOrEmpty(text) || IsLikelyLabel(text)) continue;
//                     if (validator == null || validator(text))
//                     {
//                         _logger.LogInformation(
//                             "Spatial: '{Label}' ({Lx:F0},{Ly:F0}) → '{Value}'",
//                             label.Text, lc.X, lc.Y, text);
//                         return text;
//                     }
//                 }
//             }

//             return null;
//         }

//         // ── Spatial validators ──

//         private static bool IsRegistrationNumber(string text) =>
//             RegNumberPattern.IsMatch(text.Trim());

//         private static bool IsChassisNumber(string text)
//         {
//             var t = text.Trim();
//             return t.Length == 17 && t.Any(char.IsLetter) && t.Any(char.IsDigit)
//                    && t.Count(char.IsDigit) < 14;
//         }

//         private static bool IsEngineNumber(string text)
//         {
//             var t = text.Trim().ToUpperInvariant();
//             if (t is "NIL" or "N/A" or "NA") return true;
//             return t.Length >= 4 && t.Length <= 20
//                    && Regex.IsMatch(t, @"^[A-Z0-9\-]+$")
//                    && t.Any(char.IsDigit);
//         }

//         private static bool IsPhoneNumber(string text) =>
//             Regex.IsMatch(text.Trim(), @"^\d{7,15}$");

//         private static bool IsEvregNumber(string text)
//         {
//             var t = text.Trim().ToUpperInvariant();
//             return t.Length >= 8 && t.Length <= 20
//                    && char.IsLetter(t[0]) && char.IsLetter(t[1])
//                    && t.All(char.IsLetterOrDigit);
//         }
//     }
// }
