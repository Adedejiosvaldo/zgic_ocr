var builder = WebApplication.CreateBuilder(args);


builder.Services.AddControllers();

// Add the OCR Service to the Dependency Injection container
builder.Services.AddSingleton<ZGIC_OCR.Services.IOcrService, ZGIC_OCR.Services.OcrService>();
// builder.Services.AddSingleton<ZGIC_OCR.Services.IOcrService, ZGIC_OCR.Services.OcrService>();

builder.Services.AddOpenApi();

builder.Services.AddSwaggerGen();
builder.Services.AddEndpointsApiExplorer();


var app = builder.Build();


// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        // This tells the UI where to find the generated definition
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "ZGIC_OCR API v1");
        options.RoutePrefix = string.Empty;
    });
    app.UseSwagger();
}

//app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

app.Run();
