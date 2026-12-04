using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MiTaller.Data;
using MiTaller.Models.Auth;
using MiTaller.Models.Customer;
using MiTaller.Services;
using MiTaller.Services.Audit;
using MiTaller.Services.Push;
using QuestPDF.Infrastructure;
using System.Text;
using System.Threading.RateLimiting;
using static System.Net.WebRequestMethods;

var builder = WebApplication.CreateBuilder(args);


try
{
    // Add services to the container.

    builder.Services.AddControllers(options => options.Filters.Add<MiTaller.Attributes.UploadValidationFilter>());
    // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
    {
        c.SwaggerDoc("v1", new OpenApiInfo { Title = "MiTaller API", Version = "v1" });

        // 🔹 Configurar autenticación JWT en Swagger
        c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Description = "Autenticación con JWT usando el esquema Bearer. \n\n" +
                          "Ejemplo: 'Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9...'",
            Name = "Authorization",
            In = ParameterLocation.Header,
            Type = SecuritySchemeType.ApiKey,
            Scheme = "Bearer"
        });

        c.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                },
                new List<string>()
            }
        });

    });

    builder.Services.AddCors(options =>
    {
        var adminOrigins = (builder.Configuration["Admin:AllowedOrigins"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Mobile apps and server-to-server feeds send no Origin, so only browser web apps need listing.
        var webOrigins = (builder.Configuration["Cors:AllowedOrigins"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(adminOrigins)
            .ToArray();
        var isDev = builder.Environment.IsDevelopment();
        options.AddPolicy("WebApps", policy =>
        {
            policy
                .SetIsOriginAllowed(origin => webOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)
                    || (isDev && Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback))
                .AllowAnyHeader()
                .AllowAnyMethod();
        });

        options.AddPolicy("AdminPortal", policy =>
        {
            policy
                .WithOrigins(adminOrigins)
                .AllowAnyHeader()
                .WithMethods("GET", "POST", "PUT", "DELETE");
        });
    });

    // Identity
    builder.Services.AddIdentity<BaseIdentityUser, IdentityRole<Guid>>(options =>
    {
        options.User.RequireUniqueEmail = false;
        options.Password.RequireDigit = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = true;
        options.Password.RequireUppercase = false;
        options.Password.RequireLowercase = false;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.AllowedForNewUsers = true;
    })
    .AddEntityFrameworkStores<DataContext>()
    .AddDefaultTokenProviders()
    .AddErrorDescriber<CustomIdentityErrorDescriber>();

    // Remover el validador de contraseña predeterminado
    var defaultPasswordValidator = builder.Services.FirstOrDefault(
        d => d.ServiceType == typeof(IPasswordValidator<BaseIdentityUser>) &&
             d.ImplementationType == typeof(PasswordValidator<BaseIdentityUser>)
    );
    if (defaultPasswordValidator != null)
    {
        builder.Services.Remove(defaultPasswordValidator);
    }

    // Registrar el validador de contraseña personalizado que retorna un solo error
    builder.Services.AddTransient<IPasswordValidator<BaseIdentityUser>, SingleErrorPasswordValidator<BaseIdentityUser>>();


    // Per-IP limits on /api/Auth; behind a proxy set ASPNETCORE_FORWARDEDHEADERS_ENABLED=true or every client shares one IP.
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.AddPolicy(RateLimitPolicies.Auth, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
        options.AddPolicy(RateLimitPolicies.AuthEmail, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(10) }));
    });

    // JWT
    builder.Services.AddScoped<JwtService>();
    builder.Services.AddScoped<AdminTwoFactorService>();
    builder.Services.AddScoped<SubscriptionService>();
    builder.Services.AddScoped<LegalAcknowledgmentService>();
    builder.Services.AddScoped<CustomerWelcomeMailer>();
    builder.Services.Configure<MercadoPagoSettings>(builder.Configuration.GetSection("MercadoPago"));
    builder.Services.AddHttpClient<MercadoPagoClient>();
    builder.Services.AddScoped<CommunityService>();
    builder.Services.AddScoped<ContactSettingsService>();

    // Audit log (historial global de cambios) - necesita saber quién hizo la request.
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<AuditSaveChangesInterceptor>();

    // Autorización específica para el portal admin - claim propio, no roles de Identity
    // (ver plan: una sola cuenta fija, sin infraestructura de roles sin usar en el resto
    // del proyecto).
    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("PlatformAdmin", policy =>
            policy.RequireClaim("IsPlatformAdmin", "true"));
    });
    var jwtKey = builder.Configuration["Jwt:Key"];
    var jwtIssuer = builder.Configuration["Jwt:Issuer"];

    // EmailSender
    builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("EmailSettings"));
    builder.Services.AddTransient<IEmailSender, EmailSenderService>();

    // Every saved bell notification / workshop inbox row also goes out as a phone push (FCM)
    builder.Services.AddSingleton<PushQueue>();
    builder.Services.AddSingleton<PushSender>();
    builder.Services.AddScoped<PushNotificationInterceptor>();
    builder.Services.AddHostedService<PushDispatcherService>();

    // Notificaciones de citas (in-app + correo) y el job que las dispara
    // (recordatorio ~1 día antes, cancelación automática ~4h antes si sigue "Pendiente").
    builder.Services.AddScoped<AppointmentNotificationService>();
    builder.Services.AddHostedService<AppointmentSchedulerService>();

    // Erases personal data of customers deleted more than CustomerErasure:RetentionDays ago
    builder.Services.AddHostedService<CustomerErasureService>();
    builder.Services.AddHostedService<ImageBackfillService>();
    builder.Services.AddHostedService<SubscriptionReminderService>();

    builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = false,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]))
        };
        // A password change/reset rotates the SecurityStamp and a deleted account is gone, so their old tokens stop working.
        // Tokens issued before the "stamp" claim existed only get the deleted check (they expire within 8h).
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                if (!Guid.TryParse(context.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var userId))
                {
                    context.Fail("invalid-token");
                    return;
                }
                var db = context.HttpContext.RequestServices.GetRequiredService<DataContext>();
                var user = await db.Users.AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => new { u.SecurityStamp, u.IsDeleted })
                    .FirstOrDefaultAsync();
                var stamp = context.Principal!.FindFirst(JwtService.SecurityStampClaim)?.Value;
                if (user == null || user.IsDeleted || (stamp != null && stamp != user.SecurityStamp))
                {
                    context.Fail("revoked-token");
                }
            }
        };
    });


    // DBContext
    builder.Services.AddDbContext<DataContext>((serviceProvider, options) =>
    {
        options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection"),
            sqlServerOptionsAction: sqlOptions =>
            {
                sqlOptions.EnableRetryOnFailure(maxRetryCount: 10, maxRetryDelay: TimeSpan.FromSeconds(5), errorNumbersToAdd: null);
            });
        options.AddInterceptors(
            serviceProvider.GetRequiredService<AuditSaveChangesInterceptor>(),
            serviceProvider.GetRequiredService<PushNotificationInterceptor>());
    });

    // QuestPDF licencia gratuita
    QuestPDF.Settings.License = LicenseType.Community;

    var app = builder.Build();

    // Comando de un solo uso para crear la cuenta de administrador de plataforma -
    // nunca un endpoint HTTP. Uso: dotnet run -- seed-admin correo@ejemplo.com ContraseñaSegura!
    if (args.Length > 0 && args[0] == "seed-admin")
    {
        await SeedAdminAsync(app.Services, args);
        return;
    }
    // Lost phone: dotnet MiTaller.dll disable-admin-2fa <correo>, run on the server
    if (args.Length > 1 && args[0] == "disable-admin-2fa")
    {
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BaseIdentityUser>>();
        var admin = users.Users.FirstOrDefault(u => u.Email == args[1] && u.UserType == UserType.Admin);
        if (admin == null) { Console.WriteLine("No existe una cuenta admin con ese correo."); return; }
        await scope.ServiceProvider.GetRequiredService<AdminTwoFactorService>().DisableAsync(admin);
        Console.WriteLine("Verificación en dos pasos desactivada; entra con tu contraseña y vuelve a activarla.");
        return;
    }

    app.UseSwagger();
    app.UseSwaggerUI();

    // Locally the web (http 5191) and the emulator (https 7032) share one process; a redirect breaks CORS preflights
    if (!app.Environment.IsDevelopment())
        app.UseHttpsRedirection();
    app.UseCors("WebApps");
    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseAuthorization();

    app.MapControllers();

    app.Run();
}
catch (Exception)
{

	throw;
}

static async Task SeedAdminAsync(IServiceProvider services, string[] args)
{
    if (args.Length < 3)
    {
        Console.WriteLine("Uso: dotnet run -- seed-admin <correo> <contraseña>");
        return;
    }

    var email = args[1];
    var password = args[2];

    using var scope = services.CreateScope();
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<BaseIdentityUser>>();

    var existing = await userManager.FindByEmailAsync(email);
    if (existing != null)
    {
        Console.WriteLine($"Ya existe una cuenta con ese correo (Id={existing.Id}, UserType={existing.UserType}). No se creó nada.");
        return;
    }

    var admin = new Admin
    {
        UserName = email,
        Email = email,
        FullName = "Administrador",
        UserType = UserType.Admin,
        EmailConfirmed = true,
    };

    var result = await userManager.CreateAsync(admin, password);
    if (!result.Succeeded)
    {
        Console.WriteLine("No se pudo crear la cuenta admin:");
        foreach (var error in result.Errors)
        {
            Console.WriteLine($" - {error.Description}");
        }
        return;
    }

    Console.WriteLine($"Cuenta admin creada correctamente. Id = {admin.Id}");
    Console.WriteLine("Copia ese Id al appsettings correspondiente como \"Admin:UserId\" para que el login de esta cuenta reciba el claim IsPlatformAdmin.");
}

