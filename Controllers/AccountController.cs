using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MBS_SAP.Data;
using MBS_SAP.Models;
using System.Security.Claims;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace MBS_SAP.Controllers
{
    public class AccountController : Controller
    {
        private readonly AppDbContext _context;
        private readonly Microsoft.AspNetCore.Hosting.IWebHostEnvironment _webHostEnvironment;
        private readonly MBS_SAP.Services.ImageUploadService _imageUploadService;
        private readonly MBS_SAP.Services.PostgresReplicationService _replicationService;
        private readonly IMemoryCache _cache;

        public AccountController(
            AppDbContext context, 
            Microsoft.AspNetCore.Hosting.IWebHostEnvironment webHostEnvironment, 
            MBS_SAP.Services.ImageUploadService imageUploadService,
            MBS_SAP.Services.PostgresReplicationService replicationService,
            IMemoryCache cache)
        {
            _context = context;
            _webHostEnvironment = webHostEnvironment;
            _imageUploadService = imageUploadService;
            _replicationService = replicationService;
            _cache = cache;
        }

        [HttpGet]
        public async Task<IActionResult> Login(string? returnUrl = null)
        {
            if (User.Identity?.IsAuthenticated == true)
            {
                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                {
                    return Redirect(returnUrl);
                }
                return RedirectToAction("Index", "Home");
            }
            ViewData["HideHeader"] = true;
            ViewData["HideNav"] = true;
            ViewData["ReturnUrl"] = returnUrl;
            return View();
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult AccessDenied(string? returnUrl = null)
        {
            ViewData["HideHeader"] = true;
            ViewData["HideNav"] = true;
            ViewData["ReturnUrl"] = returnUrl;
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("LoginRateLimit")]
        public async Task<IActionResult> Login(string nrp, string password, string? returnUrl = null, bool rememberMe = false)
        {
            ViewData["HideHeader"] = true;
            ViewData["HideNav"] = true;

            nrp = (nrp ?? string.Empty).Trim();
            var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var lockoutKey = $"LoginLockout_{remoteIp}_{nrp.ToLowerInvariant()}";

            if (_cache.TryGetValue(lockoutKey, out (int FailCount, DateTimeOffset? LockedUntil) lockoutState)
                && lockoutState.LockedUntil.HasValue
                && lockoutState.LockedUntil.Value > DateTimeOffset.UtcNow)
            {
                Response.StatusCode = StatusCodes.Status429TooManyRequests;
                ModelState.AddModelError("Nrp", "Terlalu banyak percobaan login gagal. Silakan coba lagi dalam 5 menit.");
                return View();
            }

            void RecordFailedAttempt()
            {
                var nextCount = lockoutState.FailCount + 1;
                DateTimeOffset? until = nextCount >= 5 ? DateTimeOffset.UtcNow.AddMinutes(5) : null;
                _cache.Set(lockoutKey, (nextCount, until), TimeSpan.FromMinutes(5));
            }

            if (string.IsNullOrEmpty(nrp))
            {
                ModelState.AddModelError("Nrp", "NRP/NIK wajib diisi!");
                return View();
            }
            if (string.IsNullOrEmpty(password))
            {
                ModelState.AddModelError("Password", "Password wajib diisi!");
                return View();
            }

            // 1. Check override in tbl_m_pengguna_sandi
            var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
            bool isValid = false;
            string fullName = "";
            int? idPerusahaan = null;
            int? idDepartemen = null;
            int? idJabatan = null;
            // Jika ada duplikat NIK (rehire/pindah perusahaan), prioritaskan yang status_aktif = 1
            var karyawanMaster = await _context.Karyawans
                .Where(k => k.NoNik == nrp)
                .OrderByDescending(k => k.StatusAktif)
                .FirstOrDefaultAsync();

            if (overridePwd != null)
            {
                if (overridePwd.KataSandi == password)
                {
                    isValid = true;
                }
            }
            else
            {
                // 2. Check vw_pengguna
                var pengguna = await _context.Penggunas.FirstOrDefaultAsync(p => p.Username == nrp && p.IsAktif);
                if (pengguna != null)
                {
                    if (pengguna.KataSandi == password)
                    {
                        isValid = true;
                        fullName = pengguna.NamaLengkap;
                        idPerusahaan = pengguna.PerusahaanId;
                        idDepartemen = pengguna.DepartemenId;
                        idJabatan = pengguna.JabatanId;
                    }
                    else if (password == "123456") // Fallback default password for active employees
                    {
                        var karyawan = await _context.Karyawans.FirstOrDefaultAsync(k => k.NoNik == nrp && k.StatusAktif);
                        if (karyawan != null)
                        {
                            isValid = true;
                            fullName = pengguna.NamaLengkap;
                            idPerusahaan = karyawan.IdPerusahaan;
                            idDepartemen = karyawan.IdDepartemen;
                            idJabatan = karyawan.IdJabatan;
                        }
                    }
                }
                else
                {
                    // 3. Check active employee fallback
                    var karyawan = await _context.Karyawans.FirstOrDefaultAsync(k => k.NoNik == nrp && k.StatusAktif);
                    if (karyawan != null && password == "123456")
                    {
                        isValid = true;
                        idPerusahaan = karyawan.IdPerusahaan;
                        idDepartemen = karyawan.IdDepartemen;
                        idJabatan = karyawan.IdJabatan;
                    }
                }
            }

            // If valid but details not resolved yet
            if (isValid && string.IsNullOrEmpty(fullName))
            {
                var pg = await _context.Penggunas.FirstOrDefaultAsync(p => p.Username == nrp);
                if (pg != null)
                {
                    fullName = pg.NamaLengkap;
                    idPerusahaan ??= pg.PerusahaanId;
                    idDepartemen ??= pg.DepartemenId;
                    idJabatan ??= pg.JabatanId;
                }
                else
                {
                    var karyawan = karyawanMaster;
                    if (karyawan != null)
                    {
                        idPerusahaan ??= karyawan.IdPerusahaan;
                        idDepartemen ??= karyawan.IdDepartemen;
                        idJabatan ??= karyawan.IdJabatan;
                        var personal = await _context.Personals.FirstOrDefaultAsync(p => p.IdPersonal == karyawan.IdPersonal);
                        if (personal != null)
                        {
                            fullName = personal.NamaLengkap;
                        }
                    }
                }
            }

            // Status karyawan di ONE DB MITRA menjadi acuan utama aktivasi akun login.
            // Wajib terdaftar di ONE DB MITRA
            if (karyawanMaster == null)
            {
                RecordFailedAttempt();
                ModelState.AddModelError("Nrp", "User tidak terdaftar.");
                return View();
            }

            // Wajib berstatus aktif di ONE DB MITRA
            if (!karyawanMaster.StatusAktif)
            {
                RecordFailedAttempt();
                ModelState.AddModelError("Nrp", "Status karyawan nonaktif di OneDB EV. Silahkan hubungi HR perusahaan.");
                return View();
            }

            if (!isValid)
            {
                RecordFailedAttempt();
                ModelState.AddModelError("Nrp", "Tidak bisa login karena password salah.");
                return View();
            }

            // Cek perusahaan yang dikecualikan dari sistem SAP
            if (ExcludedCompanies.IsExcluded(karyawanMaster.IdPerusahaan))
            {
                RecordFailedAttempt();
                ModelState.AddModelError("Nrp", "Akun tidak dapat digunakan pada sistem ini.");
                return View();
            }

            idPerusahaan = karyawanMaster.IdPerusahaan;
            idDepartemen = karyawanMaster.IdDepartemen ?? idDepartemen;
            idJabatan = karyawanMaster.IdJabatan ?? idJabatan;

            var personalMaster = await _context.Personals.FirstOrDefaultAsync(p => p.IdPersonal == karyawanMaster.IdPersonal);
            if (personalMaster != null && !string.IsNullOrWhiteSpace(personalMaster.NamaLengkap))
            {
                fullName = personalMaster.NamaLengkap;
            }

            if (string.IsNullOrEmpty(fullName))
            {
                fullName = nrp;
            }

            // Resolve names and company type role
            string companyName = "PT INDEXIM COALINDO";
            string deptName = "General";
            string mappedRole = "Operator";
            if (idPerusahaan.HasValue)
            {
                var p = await _context.Perusahaans.FirstOrDefaultAsync(x => x.PerusahaanId == idPerusahaan.Value);
                if (p != null)
                {
                    companyName = p.NamaPerusahaan ?? companyName;
                    mappedRole = p.TipePerusahaanId switch
                    {
                        1 => "Owner",
                        2 => "Maincon",
                        3 => "Subcon",
                        4 => "Vendor",
                        _ => "Operator"
                    };
                }
            }
            if (idDepartemen.HasValue)
            {
                var d = await _context.Departemens.FirstOrDefaultAsync(x => x.DepartemenId == idDepartemen.Value);
                if (d != null) deptName = d.NamaDepartemen ?? deptName;
            }

            string jobTitle = "Staff/Operator";
            if (idJabatan.HasValue)
            {
                var jab = await _context.Jabatans.FirstOrDefaultAsync(x => x.JabatanId == idJabatan.Value);
                if (!string.IsNullOrWhiteSpace(jab?.NamaJabatan))
                {
                    jobTitle = jab.NamaJabatan;
                }
            }

            // Check for role override from AppUser (managed via User Management)
            // Admin role is strictly restricted to users explicitly assigned Admin in AppUser (or default system admin)
            string role;
            var existingAppUser = await _context.AppUsers.FindAsync(nrp);
            if (existingAppUser != null && !string.IsNullOrEmpty(existingAppUser.Role))
            {
                role = NormalizeRole(existingAppUser.Role, mappedRole);
            }
            else if (string.Equals(nrp, "admin.owner", StringComparison.OrdinalIgnoreCase))
            {
                role = "Admin";
            }
            else
            {
                role = NormalizeRole(mappedRole, "Operator");
            }

            // Resolve PasswordHash for claim
            var claimPassword = overridePwd?.KataSandi;
            if (string.IsNullOrEmpty(claimPassword))
            {
                var pg = await _context.Penggunas.FirstOrDefaultAsync(p => p.Username == nrp && p.IsAktif);
                claimPassword = pg?.KataSandi ?? "123456";
            }

            // Sign in claims
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, fullName),
                new Claim(ClaimTypes.NameIdentifier, nrp),
                new Claim(ClaimTypes.Role, role),
                new Claim("Company", companyName),
                new Claim("Department", deptName),
                new Claim("JobTitle", jobTitle),
                new Claim("CompanyId", idPerusahaan?.ToString() ?? "0"),
                new Claim("PasswordHash", claimPassword)
            };

            var claimsIdentity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            var authProperties = new AuthenticationProperties
            {
                IsPersistent = rememberMe,
                ExpiresUtc = rememberMe ? DateTimeOffset.UtcNow.AddDays(30) : DateTimeOffset.UtcNow.AddHours(8)
            };

            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(claimsIdentity),
                authProperties);

            _cache.Remove(lockoutKey);

            // Update or Insert AppUser (Login History)
            if (existingAppUser == null)
            {
                var newAppUser = new AppUser
                {
                    Nik = nrp,
                    Nama = fullName,
                    Departemen = deptName,
                    Perusahaan = companyName,
                    IdPerusahaan = idPerusahaan,
                    Role = role,
                    KaryawanId = karyawanMaster?.IdKaryawan,
                    LastLogin = DateTime.Now
                };
                _context.AppUsers.Add(newAppUser);
            }
            else
            {
                existingAppUser.Nama = fullName;
                existingAppUser.Departemen = deptName;
                existingAppUser.Perusahaan = companyName;
                existingAppUser.IdPerusahaan = idPerusahaan;
                existingAppUser.KaryawanId = karyawanMaster?.IdKaryawan;
                if (string.IsNullOrEmpty(existingAppUser.Role))
                {
                    existingAppUser.Role = role;
                }
                existingAppUser.LastLogin = DateTime.Now;
                _context.AppUsers.Update(existingAppUser);
            }
            await _context.SaveChangesAsync();

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            {
                return Redirect(returnUrl);
            }
            return RedirectToAction("Index", "Home");
        }

        [HttpGet, HttpPost]
        public async Task<IActionResult> Logout()
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return RedirectToAction("Login");
        }

        [HttpGet]
        public async Task<IActionResult> ChangePassword()
        {
            if (User.Identity?.IsAuthenticated != true)
            {
                return RedirectToAction("Login");
            }

            var nrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            string currentPassword = "123456"; // default fallback

            if (!string.IsNullOrEmpty(nrp))
            {
                var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
                if (overridePwd != null && !string.IsNullOrEmpty(overridePwd.KataSandi))
                {
                    currentPassword = overridePwd.KataSandi;
                }
                else
                {
                    // coba ambil dari vw_pengguna
                    var pengguna = await _context.Penggunas.FirstOrDefaultAsync(p => p.Username == nrp && p.IsAktif);
                    if (pengguna != null && !string.IsNullOrEmpty(pengguna.KataSandi))
                    {
                        currentPassword = pengguna.KataSandi;
                    }
                }
            }

            ViewData["CurrentPassword"] = currentPassword;
            return View();
        }

        [HttpPost]
        public async Task<IActionResult> ChangePassword(string oldPassword, string newPassword, string confirmPassword)
        {
            if (User.Identity?.IsAuthenticated != true)
            {
                return RedirectToAction("Login");
            }

            if (string.IsNullOrEmpty(oldPassword) || string.IsNullOrEmpty(newPassword) || string.IsNullOrEmpty(confirmPassword))
            {
                ViewData["CurrentPassword"] = oldPassword ?? "123456";
                ViewData["Error"] = "Semua kolom wajib diisi!";
                return View();
            }

            if (newPassword != confirmPassword)
            {
                ViewData["CurrentPassword"] = oldPassword;
                ViewData["Error"] = "Password baru dan konfirmasi password tidak cocok!";
                return View();
            }

            var userNrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userNrp))
            {
                return RedirectToAction("Login");
            }

            var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == userNrp);
            bool isOldValid = false;

            if (overridePwd != null)
            {
                if (overridePwd.KataSandi == oldPassword)
                {
                    isOldValid = true;
                }
            }
            else
            {
                var pengguna = await _context.Penggunas.FirstOrDefaultAsync(p => p.Username == userNrp && p.IsAktif);
                if (pengguna != null)
                {
                    if (pengguna.KataSandi == oldPassword)
                    {
                        isOldValid = true;
                    }
                    else if (oldPassword == "123456")
                    {
                        var karyawan = await _context.Karyawans.FirstOrDefaultAsync(k => k.NoNik == userNrp && k.StatusAktif);
                        if (karyawan != null)
                        {
                            isOldValid = true;
                        }
                    }
                }
                else
                {
                    var karyawan = await _context.Karyawans.FirstOrDefaultAsync(k => k.NoNik == userNrp && k.StatusAktif);
                    if (karyawan != null && oldPassword == "123456")
                    {
                        isOldValid = true;
                    }
                }
            }

            if (!isOldValid)
            {
                ViewData["CurrentPassword"] = overridePwd?.KataSandi ?? "123456";
                ViewData["Error"] = "Password lama salah!";
                return View();
            }

            if (overridePwd != null)
            {
                overridePwd.KataSandi = newPassword;
                overridePwd.DiubahPada = DateTime.Now;
                _context.PasswordOverrides.Update(overridePwd);
            }
            else
            {
                var newOverride = new PasswordOverride
                {
                    Nrp = userNrp,
                    KataSandi = newPassword,
                    DiubahPada = DateTime.Now
                };
                _context.PasswordOverrides.Add(newOverride);
            }

            await _context.SaveChangesAsync();

            var authCache = HttpContext.RequestServices.GetService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            authCache?.Remove($"UserAuthActive_{userNrp}");

            // Re-sign in the user with the updated PasswordHash claim to keep current browser logged in
            if (User.Identity is ClaimsIdentity identity)
            {
                var existingClaim = identity.FindFirst("PasswordHash");
                if (existingClaim != null)
                {
                    identity.RemoveClaim(existingClaim);
                }
                identity.AddClaim(new Claim("PasswordHash", newPassword));

                await HttpContext.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(identity),
                    new AuthenticationProperties
                    {
                        IsPersistent = true,
                        ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8)
                    });
            }

            ViewData["CurrentPassword"] = newPassword;
            ViewData["Success"] = "Password berhasil diubah!";
            return View();
        }
        [HttpGet]
        [Authorize]
        public async Task<IActionResult> Profile()
        {
            var nrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (nrp == null) return RedirectToAction("Login");

            var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
            var pengguna = await _context.Penggunas.FirstOrDefaultAsync(p => p.Username == nrp);
            var karyawan = await _context.Karyawans.Where(k => k.NoNik == nrp).OrderByDescending(k => k.StatusAktif).FirstOrDefaultAsync();

            var personal = karyawan != null ? await _context.Personals.FirstOrDefaultAsync(p => p.IdPersonal == karyawan.IdPersonal) : null;
            
            int? deptId = karyawan?.IdDepartemen ?? pengguna?.DepartemenId;
            int? compId = karyawan?.IdPerusahaan ?? pengguna?.PerusahaanId;
            int? jabId = karyawan?.IdJabatan ?? pengguna?.JabatanId;

            var dept = deptId.HasValue ? await _context.Departemens.FirstOrDefaultAsync(d => d.DepartemenId == deptId) : null;
            var comp = compId.HasValue ? await _context.Perusahaans.FirstOrDefaultAsync(c => c.PerusahaanId == compId) : null;
            var jab = jabId.HasValue ? await _context.Jabatans.FirstOrDefaultAsync(j => j.JabatanId == jabId) : null;

            // Hitung pencapaian safety bulan ini
            var now = DateTime.Now;
            var startOfMonth = new DateTime(now.Year, now.Month, 1);

            int myHazards = await _context.HazardReports.Where(h => !h.IsDeleted && h.Nik == nrp && h.CreatedAt >= startOfMonth).Select(h => new { h.Tanggal, h.Waktu, h.Lokasi, Temuan = h.Temuan.Substring(0, 100) }).Distinct().CountAsync();
            int myInspections = await _context.Inspections.Where(i => !i.IsDeleted && i.Nik == nrp && i.CreatedAt >= startOfMonth).Select(i => new { i.Tanggal, i.Waktu }).Distinct().CountAsync();
            int mySafetyTalks = await _context.SafetyTalks.Where(s => !s.IsDeleted && s.Nik == nrp && s.CreatedAt >= startOfMonth).Select(s => new { s.Tanggal, s.Waktu }).Distinct().CountAsync();
            int myP5ms = await _context.P5ms.Where(p => !p.IsDeleted && p.Nik == nrp && p.CreatedAt >= startOfMonth).Select(p => new { p.Tanggal, p.Waktu }).Distinct().CountAsync();

            int totalSubmissions = myHazards + myInspections + mySafetyTalks + myP5ms;
            double complianceRate = Math.Min((totalSubmissions / 4.0) * 100.0, 100.0);

            string badgeName = "Safety Novice";
            string badgeIcon = "bi-shield-slash";
            string badgeColor = "#9ca3af";

            if (totalSubmissions >= 5)
            {
                badgeName = "Safety Hero (Gold)";
                badgeIcon = "bi-shield-fill-check";
                badgeColor = "#fbbf24";
            }
            else if (totalSubmissions >= 3)
            {
                badgeName = "Safety Champion (Silver)";
                badgeIcon = "bi-shield-fill-star";
                badgeColor = "#cbd5e1";
            }
            else if (totalSubmissions >= 1)
            {
                badgeName = "Safety Aware (Bronze)";
                badgeIcon = "bi-shield-fill";
                badgeColor = "#b45309";
            }

            ViewData["ProfilePic"] = overridePwd?.ProfilePicture;
            ViewData["HasAgreed"] = overridePwd?.HasAgreedToTerms ?? false;
            ViewData["Department"] = dept?.NamaDepartemen ?? User.FindFirst("Department")?.Value ?? "-";
            ViewData["Company"] = comp?.NamaPerusahaan ?? User.FindFirst("Company")?.Value ?? "-";
            ViewData["JobTitle"] = jab?.NamaJabatan ?? "Staff/Operator";
            ViewData["FullName"] = personal?.NamaLengkap ?? pengguna?.NamaLengkap ?? User.Identity?.Name;
            ViewData["Nrp"] = nrp;
            ViewData["Email"] = personal?.EmailPribadi ?? pengguna?.Email ?? "-";
            ViewData["Phone"] = personal?.Hp1 ?? "-";

            // Safety stats
            ViewData["MyHazards"] = myHazards;
            ViewData["MyInspections"] = myInspections;
            ViewData["MySafetyTalks"] = mySafetyTalks;
            ViewData["MyP5ms"] = myP5ms;
            ViewData["TotalSubmissions"] = totalSubmissions;
            ViewData["ComplianceRate"] = Math.Round(complianceRate, 0);
            ViewData["BadgeName"] = badgeName;
            ViewData["BadgeIcon"] = badgeIcon;
            ViewData["BadgeColor"] = badgeColor;

            ViewData["ActiveTab"] = "Profile";
            return View();
        }

        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SyncPostgresData()
        {
            var nrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (nrp == null) return Json(new { success = false, message = "User tidak terautentikasi." });

            try
            {
                var result = await _replicationService.ReplicateForUserAsync(nrp, HttpContext.RequestAborted);

                int totalInserted = result.HazardInserted + result.InspectionInserted + result.CoachingInserted + 
                                    result.ObservationInserted + result.P2hInserted + result.P5mInserted + result.SafetyTalkInserted;
                int totalUpdated = result.HazardUpdated + result.InspectionUpdated + result.CoachingUpdated + 
                                   result.ObservationUpdated + result.P2hUpdated + result.P5mUpdated + result.SafetyTalkUpdated;

                return Json(new { 
                    success = true, 
                    message = $"Sinkronisasi berhasil! {totalInserted} data baru ditambahkan, {totalUpdated} data diperbarui." 
                });
            }
            catch (Exception ex)
            {
                var fullMessage = ex.Message;
                var inner = ex.InnerException;
                while (inner != null)
                {
                    fullMessage += " -> " + inner.Message;
                    inner = inner.InnerException;
                }
                return Json(new { success = false, message = $"Gagal sinkronisasi: {fullMessage}" });
            }
        }


        [HttpPost]
        [Authorize]
        public async Task<IActionResult> UpdateProfilePicture(IFormFile photo)
        {
            var nrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (nrp == null || photo == null || photo.Length == 0) return RedirectToAction("Profile");

            var photoPath = await _imageUploadService.UploadAndCompressImageAsync(photo, "profiles", nrp);
            
            if (photoPath != null)
            {
                var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
                if (overridePwd == null)
                {
                    overridePwd = new PasswordOverride { Nrp = nrp, KataSandi = "123456", ProfilePicture = photoPath };
                    _context.PasswordOverrides.Add(overridePwd);
                }
                else
                {
                    overridePwd.ProfilePicture = photoPath;
                }
                await _context.SaveChangesAsync();
            }

            TempData["SuccessMessage"] = "Foto profil berhasil diperbarui!";
            return RedirectToAction("Profile");
        }

        [HttpGet]
        [Authorize]
        public async Task<IActionResult> UserAgreement()
        {
            var nrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
            ViewData["HasAgreed"] = overridePwd?.HasAgreedToTerms ?? false;
            return View();
        }

        [HttpPost]
        [Authorize]
        public async Task<IActionResult> AgreeToTerms()
        {
            var nrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (nrp == null) return RedirectToAction("Login");

            var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
            if (overridePwd == null)
            {
                overridePwd = new PasswordOverride { Nrp = nrp, KataSandi = "123456", HasAgreedToTerms = true };
                _context.PasswordOverrides.Add(overridePwd);
            }
            else
            {
                overridePwd.HasAgreedToTerms = true;
            }
            await _context.SaveChangesAsync();

            return RedirectToAction("Index", "Home");
        }
        [HttpPost]
        [Authorize]
        public async Task<IActionResult> ResetPassword()
        {
            var nrp = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (nrp == null) return RedirectToAction("Login");

            const string defaultPassword = "123456";

            var overridePwd = await _context.PasswordOverrides.FirstOrDefaultAsync(p => p.Nrp == nrp);
            if (overridePwd != null)
            {
                overridePwd.KataSandi = defaultPassword;
                overridePwd.DiubahPada = DateTime.Now;
                _context.PasswordOverrides.Update(overridePwd);
            }
            else
            {
                // Buat entri baru dengan password default
                var newOverride = new PasswordOverride
                {
                    Nrp = nrp,
                    KataSandi = defaultPassword,
                    DiubahPada = DateTime.Now
                };
                _context.PasswordOverrides.Add(newOverride);
            }

            await _context.SaveChangesAsync();
            TempData["SuccessMessage"] = "Password berhasil direset ke default: 123456. Silakan ganti password Anda setelah login berikutnya.";
            return RedirectToAction("Profile");
        }
        private static string NormalizeRole(string? role, string fallback)
        {
            var value = (role ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            if (string.Equals(value, "Admin", StringComparison.OrdinalIgnoreCase)) return "Admin";
            if (string.Equals(value, "Owner", StringComparison.OrdinalIgnoreCase)) return "Owner";
            if (string.Equals(value, "Maincon", StringComparison.OrdinalIgnoreCase)) return "Maincon";
            if (string.Equals(value, "Subcon", StringComparison.OrdinalIgnoreCase)) return "Subcon";
            if (string.Equals(value, "Vendor", StringComparison.OrdinalIgnoreCase)) return "Vendor";
            if (string.Equals(value, "Operator", StringComparison.OrdinalIgnoreCase)) return "Operator";

            return fallback;
        }
    }
}
