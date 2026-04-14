using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ZGIC_OCR.Services;
using System.IO;
using System.Threading.Tasks;

namespace ZGIC_OCR.Controllers
{
    /// <summary>
    /// OCR service for extracting vehicle license information from images and PDFs.
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    public class OCR : ControllerBase
    {
        private readonly IOcrService _ocrService;

        public OCR(IOcrService ocrService)
        {
            _ocrService = ocrService;
        }

        /// <summary>
        /// Simple health check to verify service availability.
        /// </summary>
        /// <returns>HTTP 200 Ok status.</returns>
        [HttpGet("health")]
        public IActionResult GetHealth()
        {
            return Ok(new { StatusCode = 200 });
        }

        /// <summary>
        /// Uploads a document (PDF or Image) to extract vehicle license details using PaddleOCR.
        /// </summary>
        /// <param name="file">The file containing the vehicle license(s).</param>
        /// <returns>A result object containing the extracted fields if successful.</returns>
        [HttpPost("upload")]
        public async Task<IActionResult> UploadFile(IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file uploaded.");

            var contentType = file.ContentType.ToLowerInvariant();
            bool isPdf = contentType == "application/pdf" ||
                         Path.GetExtension(file.FileName).Equals(".pdf", System.StringComparison.OrdinalIgnoreCase);
            bool isImage = contentType.StartsWith("image/");

            if (!isPdf && !isImage)
                return BadRequest("Only PDF or image files are allowed.");

            try
            {
                using var memoryStream = new MemoryStream();
                await file.CopyToAsync(memoryStream);
                var fileBytes = memoryStream.ToArray();

                if (isPdf)
                {
                    var results = await _ocrService.ExtractVehicleLicensesFromPdfAsync(fileBytes);
                    return Ok(results);
                }
                else
                {
                    var result = await _ocrService.ExtractVehicleLicenseAsync(fileBytes);
                    return Ok(result);
                }
            }
            catch (System.Exception ex)
            {
                return StatusCode(500, new { Message = "An error occurred during processing.", Error = ex.Message });
            }
        }
    }
}
