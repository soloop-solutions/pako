using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<SefDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Sef")));

var app = builder.Build();

app.Run();
