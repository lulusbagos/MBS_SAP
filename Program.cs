using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using MBS_SAP.Data;
using MBS_SAP.Services;
using Microsoft.Extensions.FileProviders;
using System.IO;
using System.IO.Compression;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

var builder = WebApplication.CreateBuilder(args);

// Persist Data Protection Keys to prevent cookie invalidation when app restarts or is re-published
var keysFolder = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "Keys");
if (!Directory.Exists(keysFolder))
{
    Directory.CreateDirectory(keysFolder);
}
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysFolder))
    .SetApplicationName("MBS_SAP");

// Add services to the container.
builder.Services.AddControllersWithViews();
builder.Services.AddScoped<MBS_SAP.Services.CompanyHierarchyService>();
builder.Services.AddScoped<MBS_SAP.Services.ImageUploadService>();
builder.Services.Configure<PostgresReplicationOptions>(builder.Configuration.GetSection("PostgresReplication"));
builder.Services.AddScoped<PostgresReplicationService>();
builder.Services.AddHostedService<PostgresReplicationScheduler>();
builder.Services.AddScoped<MBS_SAP.Services.SapQualityService>();
builder.Services.AddHostedService<MBS_SAP.Services.SapQualityAuditScheduler>();
builder.Services.AddScoped<MBS_SAP.Services.IndeximRosterService>();
builder.Services.AddHostedService<MBS_SAP.Services.IndeximRosterSyncScheduler>();
builder.Services.Configure<MBS_SAP.Services.EwsArgatechOptions>(builder.Configuration.GetSection("EwsArgatech"));
builder.Services.AddSingleton<MBS_SAP.Services.EwsArgatechService>();
builder.Services.AddHostedService<MBS_SAP.Services.EwsArgatechSyncScheduler>();
builder.Services.AddHttpClient();
builder.Services.AddMemoryCache();

// Response Compression (Brotli + Gzip) — reduces bandwidth for 50K users significantly
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
    {
        "application/json", "text/html", "text/css",
        "application/javascript", "image/svg+xml"
    });
});
builder.Services.Configure<BrotliCompressionProviderOptions>(opt => opt.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(opt => opt.Level = CompressionLevel.Fastest);

// Forwarded headers for reverse proxy / IIS domain hosting
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownProxies.Clear();
});

// Disable Kestrel Server header disclosure
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.AddServerHeader = false;
});

// Configure HSTS (HTTP Strict Transport Security)
builder.Services.AddHsts(options =>
{
    options.Preload = true;
    options.IncludeSubDomains = true;
    options.MaxAge = TimeSpan.FromDays(365);
});

// Configure Antiforgery, Session, and Rate Limiter
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
    options.Cookie.Name = ".MBS_SAP.Antiforgery";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

builder.Services.AddSession(options =>
{
    options.Cookie.Name = ".MBS_SAP.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.Cookie.IsEssential = true;
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("LoginRateLimit", httpContext =>
    {
        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: remoteIp,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

// Register DbContext with SQL Server
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<AppDbContext>(options =>
{
    options.UseSqlServer(connectionString, sqlServerOptionsAction =>
        sqlServerOptionsAction.EnableRetryOnFailure(
            maxRetryCount: 10,
            maxRetryDelay: TimeSpan.FromSeconds(3),
            errorNumbersToAdd: null));
    if (builder.Environment.IsDevelopment())
    {
        options.EnableDetailedErrors();
        options.EnableSensitiveDataLogging();
    }
});

// Add Cookie Authentication with Real-time Session Invalidation
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = ".MBS_SAP.Auth";
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.LogoutPath = "/Account/Logout";
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Events = new CookieAuthenticationEvents
        {
            OnValidatePrincipal = async context =>
            {
                try
                {
                    var nrp = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    var passwordClaim = context.Principal?.FindFirst("PasswordHash")?.Value;
                    
                    if (!string.IsNullOrEmpty(nrp))
                    {
                        var cache = context.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
                        var cacheKey = $"UserAuthActive_{nrp}";
                        
                        if (!cache.TryGetValue(cacheKey, out string? currentPassword))
                        {
                            var dbContext = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                            
                            // Check if employee or user exists and active
                            var karyawan = await dbContext.Karyawans.FirstOrDefaultAsync(k => k.NoNik == nrp && k.StatusAktif);
                            var pengguna = await dbContext.Penggunas.FirstOrDefaultAsync(p => p.Username == nrp && p.IsAktif);

                            if (karyawan == null && pengguna == null)
                            {
                                context.RejectPrincipal();
                                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                                return;
                            }
                            
                            // Check if password has changed since cookie was issued
                            var overridePwd = await dbContext.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
                            currentPassword = overridePwd?.KataSandi;
                            if (string.IsNullOrEmpty(currentPassword))
                            {
                                currentPassword = pengguna?.KataSandi ?? "123456";
                            }
                            
                            cache.Set(cacheKey, currentPassword, TimeSpan.FromMinutes(5));
                        }
                        
                        if (!string.IsNullOrEmpty(passwordClaim) && !string.IsNullOrEmpty(currentPassword) && passwordClaim != currentPassword)
                        {
                            context.RejectPrincipal();
                            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                        }
                    }
                }
                catch (Exception)
                {
                    // Catch DB hiccups so logged in users are not forcefully signed out on domain
                }
            }
        };
    });

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseForwardedHeaders();

// Security Headers Middleware (A+ Security Score)
app.Use(async (context, next) =>
{
    // Prevent MIME-sniffing
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";

    // Prevent Clickjacking
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";

    // Referrer policy
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";

    // Hardware & Device permissions
    context.Response.Headers["Permissions-Policy"] = "camera=(self), microphone=(), geolocation=(self)";

    // Content Security Policy
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; " +
        "script-src 'self' 'unsafe-inline' 'unsafe-eval' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://cdn.datatables.net https://unpkg.com https://static.cloudflareinsights.com; " +
        "script-src-elem 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://cdn.datatables.net https://unpkg.com https://static.cloudflareinsights.com; " +
        "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://cdn.datatables.net https://unpkg.com; " +
        "style-src-elem 'self' 'unsafe-inline' https://fonts.googleapis.com https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://cdn.datatables.net https://unpkg.com; " +
        "font-src 'self' data: https://fonts.gstatic.com https://cdn.jsdelivr.net https://cdnjs.cloudflare.com; " +
        "img-src 'self' data: blob: https://erp.indexim.co.id https://*.tile.openstreetmap.org https://server.arcgisonline.com https://*.basemaps.cartocdn.com; " +
        "connect-src 'self' https://nominatim.openstreetmap.org https://cdn.datatables.net https://cloudflareinsights.com; " +
        "frame-ancestors 'self';";

    // Hide Server information
    context.Response.Headers.Remove("Server");
    context.Response.Headers.Remove("X-Powered-By");

    await next();
});

app.UseResponseCompression(); // Must be before UseStaticFiles
app.UseStaticFiles();

app.UseRouting();
app.UseRateLimiter();

var externalFilesPath = @"C:\MinePermitFiles\MBS";
if (!Directory.Exists(externalFilesPath))
{
    Directory.CreateDirectory(externalFilesPath);
}
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(externalFilesPath),
    RequestPath = "/uploads"
});

app.UseSession();
app.UseAuthentication();

// Authenticated Cache-Control & Same-Origin CSRF Guard Middleware
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    bool isStaticAsset = path.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/images/", StringComparison.OrdinalIgnoreCase);

    if (!isStaticAsset && context.User?.Identity?.IsAuthenticated == true)
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            context.Response.Headers["Pragma"] = "no-cache";
            context.Response.Headers["Expires"] = "0";
            return Task.CompletedTask;
        });
    }

    // Same-Origin CSRF Guard for state-changing non-mobile-API requests
    var method = context.Request.Method;
    bool isStateChanging = HttpMethods.IsPost(method)
        || HttpMethods.IsPut(method)
        || HttpMethods.IsDelete(method)
        || HttpMethods.IsPatch(method);

    if (isStateChanging && !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
    {
        var secFetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Forbidden: Cross-site request blocked.");
            return;
        }

        var expectedHost = context.Request.Host.Host;
        var origin = context.Request.Headers["Origin"].ToString();
        if (!string.IsNullOrEmpty(origin))
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri) ||
                !string.Equals(originUri.Host, expectedHost, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Forbidden: Cross-origin request blocked.");
                return;
            }
        }
        else
        {
            var referer = context.Request.Headers["Referer"].ToString();
            if (!string.IsNullOrEmpty(referer))
            {
                if (!Uri.TryCreate(referer, UriKind.Absolute, out var refererUri) ||
                    !string.Equals(refererUri.Host, expectedHost, StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Forbidden: Cross-origin referer blocked.");
                    return;
                }
            }
        }
    }

    await next();
});

app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Account}/{action=Login}/{id?}");

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<MBS_SAP.Data.AppDbContext>();
    try {
        dbContext.Database.ExecuteSqlRaw(@"
            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[tbl_t_attendance_record]') AND name = N'latitude')
            BEGIN
                ALTER TABLE tbl_t_attendance_record ADD Latitude float NULL;
            END
            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[tbl_t_attendance_record]') AND name = N'longitude')
            BEGIN
                ALTER TABLE tbl_t_attendance_record ADD Longitude float NULL;
            END
            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[tbl_t_incident_news]') AND name = N'perusahaan_id')
            BEGIN
                ALTER TABLE tbl_t_incident_news ADD perusahaan_id int NULL;
            END

            IF OBJECT_ID(N'[dbo].[tbl_t_gci_report]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tbl_t_gci_report] (
                    [id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [tanggal] DATE NOT NULL DEFAULT CAST(GETDATE() AS DATE),
                    [waktu] TIME NOT NULL DEFAULT CAST(GETDATE() AS TIME),
                    [nik] NVARCHAR(50) NOT NULL,
                    [nama] NVARCHAR(150) NOT NULL,
                    [departemen] NVARCHAR(100) NULL,
                    [perusahaan] NVARCHAR(200) NULL,
                    [perusahaan_id] INT NULL,
                    [area] NVARCHAR(100) NOT NULL,
                    [lokasi] NVARCHAR(200) NOT NULL,
                    [detil_lokasi] NVARCHAR(250) NULL,
                    [pit] NVARCHAR(100) NULL,
                    [nama_lereng] NVARCHAR(100) NULL,
                    [area_type] NVARCHAR(50) NULL DEFAULT 'Highwall',
                    [shift] NVARCHAR(20) NULL,
                    [latitude] NVARCHAR(50) NULL,
                    [longitude] NVARCHAR(50) NULL,
                    [skor_geometri_lereng] INT NOT NULL DEFAULT 100,
                    [skor_kondisi_crest_toe] INT NOT NULL DEFAULT 100,
                    [skor_tension_crack] INT NOT NULL DEFAULT 100,
                    [skor_kestabilan_batuan] INT NOT NULL DEFAULT 100,
                    [skor_rembesan_drainase] INT NOT NULL DEFAULT 100,
                    [skor_pemantauan_sensor] INT NOT NULL DEFAULT 100,
                    [skor_demarkasi_zona] INT NOT NULL DEFAULT 100,
                    [skor_kepatuhan_rekomendasi] INT NOT NULL DEFAULT 100,
                    [total_score] FLOAT NOT NULL DEFAULT 100,
                    [kategori_index] NVARCHAR(50) NOT NULL DEFAULT 'Baik',
                    [tarp_level] NVARCHAR(50) NOT NULL DEFAULT 'GREEN',
                    [catatan] NVARCHAR(2000) NULL,
                    [tindakan_perbaikan] NVARCHAR(2000) NULL,
                    [pic] NVARCHAR(100) NULL,
                    [foto_url] NVARCHAR(500) NULL,
                    [peta_hazard_url] NVARCHAR(500) NULL,
                    [is_deleted] BIT NOT NULL DEFAULT 0,
                    [created_at] DATETIME NOT NULL DEFAULT GETDATE(),
                    [updated_at] DATETIME NULL
                );
            END

            IF EXISTS (SELECT * FROM sys.tables WHERE name = 'tbl_t_gci_report')
            BEGIN
                IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('tbl_t_gci_report') AND name = 'jenis_inspeksi')
                BEGIN
                    ALTER TABLE tbl_t_gci_report ADD 
                        jenis_inspeksi NVARCHAR(50) NULL,
                        pja_nama NVARCHAR(100) NULL,
                        pja_nik NVARCHAR(50) NULL,
                        elevasi_rl FLOAT NULL,
                        tinggi_jenjang FLOAT NULL,
                        lebar_berm FLOAT NULL,
                        actual_face_angle FLOAT NULL,
                        design_face_angle FLOAT NULL,
                        overall_slope_angle FLOAT NULL,
                        kondisi_desain NVARCHAR(50) NULL,
                        kondisi_retakan NVARCHAR(50) NULL,
                        kondisi_rockfall NVARCHAR(50) NULL,
                        kondisi_bulging NVARCHAR(50) NULL,
                        kondisi_rembesan NVARCHAR(50) NULL,
                        debit_rembesan FLOAT NULL,
                        kondisi_erosi NVARCHAR(50) NULL,
                        kondisi_settlement NVARCHAR(50) NULL,
                        lebar_retakan_mm FLOAT NULL,
                        panjang_retakan_m FLOAT NULL,
                        kedalaman_retakan_m FLOAT NULL,
                        arah_retakan NVARCHAR(50) NULL,
                        pertumbuhan_retakan NVARCHAR(50) NULL,
                        kecepatan_retakan NVARCHAR(50) NULL,
                        peta_monitoring_url NVARCHAR(500) NULL,
                        peta_desain_url NVARCHAR(500) NULL,
                        status_workflow NVARCHAR(50) NULL DEFAULT 'Menunggu Review PJA';
                END

                IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('tbl_t_gci_report') AND name = 'pic_nik')
                BEGIN
                    ALTER TABLE tbl_t_gci_report ADD 
                        pic_nik NVARCHAR(50) NULL,
                        judul_temuan NVARCHAR(250) NULL,
                        due_date DATETIME NULL,
                        foto_temuan_url NVARCHAR(500) NULL,
                        foto_rekomendasi_url NVARCHAR(500) NULL;
                END
            END

            IF OBJECT_ID(N'[dbo].[tbl_t_coaching]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tbl_t_coaching] (
                    [id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [foto] NVARCHAR(500) NULL,
                    [tanggal] DATETIME NOT NULL,
                    [waktu] TIME NOT NULL,
                    [nama] NVARCHAR(150) NOT NULL,
                    [nik] NVARCHAR(50) NOT NULL,
                    [departemen] NVARCHAR(150) NULL,
                    [area] NVARCHAR(150) NULL,
                    [lokasi] NVARCHAR(150) NULL,
                    [detil_lokasi] NVARCHAR(250) NULL,
                    [tema] NVARCHAR(100) NULL,
                    [feedback] NVARCHAR(MAX) NULL,
                    [komitmen] NVARCHAR(MAX) NULL,
                    [perusahaan_id] INT NULL,
                    [is_deleted] BIT NOT NULL DEFAULT 0,
                    [created_at] DATETIME NOT NULL DEFAULT GETDATE()
                );
            END

            IF OBJECT_ID(N'[dbo].[tbl_t_coaching_participant]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tbl_t_coaching_participant] (
                    [id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [coaching_id] INT NOT NULL,
                    [nik] NVARCHAR(50) NOT NULL,
                    [nama] NVARCHAR(150) NOT NULL,
                    CONSTRAINT [FK_tbl_t_coaching_participant_tbl_t_coaching] FOREIGN KEY ([coaching_id]) REFERENCES [dbo].[tbl_t_coaching] ([id]) ON DELETE CASCADE
                );
            END

            IF OBJECT_ID(N'[dbo].[tbl_m_roster]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tbl_m_roster] (
                    [id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [nik] NVARCHAR(50) NOT NULL,
                    [awal_dinas] DATE NOT NULL,
                    [akhir_dinas] DATE NOT NULL,
                    [awal_cuti] DATE NOT NULL,
                    [akhir_cuti] DATE NOT NULL,
                    [tipe_roster] NVARCHAR(50) NOT NULL DEFAULT 'REGULER',
                    [keterangan] NVARCHAR(255) NULL,
                    [created_at] DATETIME NOT NULL DEFAULT GETDATE(),
                    [updated_at] DATETIME NULL
                );
            END
            ELSE
            BEGIN
                IF NOT EXISTS (SELECT * FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'tbl_m_roster' AND COLUMN_NAME = 'tipe_roster')
                BEGIN
                    ALTER TABLE tbl_m_roster ADD tipe_roster NVARCHAR(50) NOT NULL DEFAULT 'REGULER' WITH VALUES;
                END
                IF NOT EXISTS (SELECT * FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'tbl_m_roster' AND COLUMN_NAME = 'keterangan')
                BEGIN
                    ALTER TABLE tbl_m_roster ADD keterangan NVARCHAR(255) NULL;
                END
            END

            IF OBJECT_ID(N'[dbo].[tbl_m_penilaian_kualitas_sap]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tbl_m_penilaian_kualitas_sap] (
                    [id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [program_type] VARCHAR(50) NOT NULL,
                    [program_id] INT NOT NULL,
                    [rating] INT NOT NULL,
                    [notes] NVARCHAR(1000) NULL,
                    [created_by] NVARCHAR(150) NOT NULL,
                    [created_at] DATETIME NOT NULL DEFAULT GETDATE()
                );
                CREATE NONCLUSTERED INDEX [IX_tbl_m_penilaian_kualitas_sap_program] 
                ON [dbo].[tbl_m_penilaian_kualitas_sap] ([program_type], [program_id]);
            END

            -- Add non-clustered composite indexes to prevent execution timeouts on safety calculations
            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_hazard_report_nik_is_deleted_created_at' AND object_id = OBJECT_ID('tbl_t_hazard_report'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_hazard_report_nik_is_deleted_created_at
                ON tbl_t_hazard_report (nik, is_deleted, created_at DESC)
                INCLUDE (tanggal, status_temuan, lokasi, area, temuan, nama);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_hazard_report_is_deleted_created_at' AND object_id = OBJECT_ID('tbl_t_hazard_report'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_hazard_report_is_deleted_created_at
                ON tbl_t_hazard_report (is_deleted, created_at DESC);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_hazard_report_is_deleted_tanggal' AND object_id = OBJECT_ID('tbl_t_hazard_report'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_hazard_report_is_deleted_tanggal
                ON tbl_t_hazard_report (is_deleted, tanggal)
                INCLUDE (nik, temuan, lokasi, perusahaan_id, status_temuan, created_at);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_hazard_report_perusahaan_deleted_created' AND object_id = OBJECT_ID('tbl_t_hazard_report'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_hazard_report_perusahaan_deleted_created
                ON tbl_t_hazard_report (perusahaan_id, is_deleted, created_at DESC)
                INCLUDE (nik);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_hazard_report_nik_pja_is_deleted_created_at' AND object_id = OBJECT_ID('tbl_t_hazard_report'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_hazard_report_nik_pja_is_deleted_created_at
                ON tbl_t_hazard_report (nik_pja, is_deleted, created_at DESC)
                INCLUDE (tanggal, status_temuan, lokasi, area, temuan, nama);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_hazard_report_is_deleted_area' AND object_id = OBJECT_ID('tbl_t_hazard_report'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_hazard_report_is_deleted_area
                ON tbl_t_hazard_report (is_deleted, area);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_inspection_nik_is_deleted_created_at' AND object_id = OBJECT_ID('tbl_t_inspection'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_inspection_nik_is_deleted_created_at
                ON tbl_t_inspection (nik, is_deleted, created_at DESC)
                INCLUDE (tanggal, jenis_inspeksi, area, nama);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_inspection_nik_pja_is_deleted_created_at' AND object_id = OBJECT_ID('tbl_t_inspection'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_inspection_nik_pja_is_deleted_created_at
                ON tbl_t_inspection (nik_pja, is_deleted, created_at DESC)
                INCLUDE (tanggal, jenis_inspeksi, area, nama);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_inspection_is_deleted_tanggal' AND object_id = OBJECT_ID('tbl_t_inspection'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_inspection_is_deleted_tanggal
                ON tbl_t_inspection (is_deleted, tanggal)
                INCLUDE (nik, jenis_inspeksi, lokasi, perusahaan_id, pja, nik_pja, departemen_pja, catatan, created_at);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_safety_talk_nik_is_deleted_created_at' AND object_id = OBJECT_ID('tbl_t_safety_talk'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_safety_talk_nik_is_deleted_created_at
                ON tbl_t_safety_talk (nik, is_deleted, created_at);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_p5m_nik_is_deleted_created_at' AND object_id = OBJECT_ID('tbl_t_p5m'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_p5m_nik_is_deleted_created_at
                ON tbl_t_p5m (nik, is_deleted, created_at);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_m_roster_nik' AND object_id = OBJECT_ID('tbl_m_roster'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_m_roster_nik
                ON tbl_m_roster (nik);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_observation_nik' AND object_id = OBJECT_ID('tbl_t_observation'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_observation_nik ON tbl_t_observation (nik) INCLUDE (is_deleted, created_at);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_coaching_nik' AND object_id = OBJECT_ID('tbl_t_coaching'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_coaching_nik ON tbl_t_coaching (nik) INCLUDE (is_deleted, created_at);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_coaching_participant_nik' AND object_id = OBJECT_ID('tbl_t_coaching_participant'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_coaching_participant_nik ON tbl_t_coaching_participant (nik);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_action_plan_nik' AND object_id = OBJECT_ID('tbl_t_action_plan'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_action_plan_nik ON tbl_t_action_plan (nik) INCLUDE (is_deleted);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_action_plan_nik_pja' AND object_id = OBJECT_ID('tbl_t_action_plan'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_action_plan_nik_pja ON tbl_t_action_plan (nik_pja) INCLUDE (is_deleted);
            END

            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_action_plan_nik_pic' AND object_id = OBJECT_ID('tbl_t_action_plan'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_action_plan_nik_pic ON tbl_t_action_plan (nik_pic) INCLUDE (is_deleted);
            END

            -- Critical: ActionPlan date-range + company filter index (used on every Index page load)
            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_action_plan_deleted_tanggal_company' AND object_id = OBJECT_ID('tbl_t_action_plan'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_action_plan_deleted_tanggal_company
                ON tbl_t_action_plan (is_deleted, tanggal, perusahaan_id)
                INCLUDE (nik, nik_pja, nik_pic, status, rencana_perbaikan, departemen, departemen_pja, departemen_pic, created_at);
            END

            -- Critical: ActionPlan status filter index
            IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_tbl_t_action_plan_status_deleted' AND object_id = OBJECT_ID('tbl_t_action_plan'))
            BEGIN
                CREATE NONCLUSTERED INDEX IX_tbl_t_action_plan_status_deleted
                ON tbl_t_action_plan (status, is_deleted)
                INCLUDE (tanggal, perusahaan_id, nik, nik_pja, nik_pic);
            END
        ");
     } catch {
        // Ignored, columns might already exist
    }
}

app.Run();
