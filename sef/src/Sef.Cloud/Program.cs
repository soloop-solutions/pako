using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<SefDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Sef")));
builder.Services.AddControllers();
builder.Services.AddOpenApi();

var app = builder.Build();

app.MapOpenApi();
app.MapControllers();

app.Run();

public partial class Program;
