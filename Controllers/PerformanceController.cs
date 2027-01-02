using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MBS_SAP.Data;
using MBS_SAP.Models;
using ClosedXML.Excel;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MBS_SAP.Controllers
{
    [Authorize]
    public class PerformanceController : Controller
    {
        private readonly AppDbContext _context;
        private readonly MBS_SAP.Services.SapQualityService _qualityService;
        private readonly MBS_SAP.Services.IndeximRosterService _indeximRosterService;

        public PerformanceController(
            AppDbContext context, 
            MBS_SAP.Services.SapQualityService qualityService,
            MBS_SAP.Services.IndeximRosterService indeximRosterService)
        {
            _context = context;
            _qualityService = qualityService;
            _indeximRosterService = indeximRosterService;
        }

        private (int onsiteDays, bool hasRoster, bool isOneSync) ComputeEmployeeOnsiteDays(
            int idPerusahaan,
            string nik,
            DateTime effectiveStart,
            DateTime monthStart,
            DateTime monthEnd,
            int totalDaysInMonth,
            List<Roster>? relevantRosters,
            Dictionary<string, MBS_SAP.Services.IndeximRosterMonthSummary>? indeximSummaries)
        {
            bool isIndexim = (idPerusahaan == MBS_SAP.Services.IndeximRosterService.IndeximCompanyId);
            if (isIndexim && indeximSummaries != null && indeximSummaries.TryGetValue(nik, out var oneSummary) && oneSummary.HasOneRoster)
            {
                int baseWorkDays = oneSummary.WorkDays;
                int overlappingTugasDays = 0;
                if (relevantRosters != null && relevantRosters.Any(r => r.TipeRoster == "TUGAS"))
                {
                    for (var cur = effectiveStart.Date; cur <= monthEnd.Date; cur = cur.AddDays(1))
                    {
                        bool isTugas = relevantRosters.Any(r => r.TipeRoster == "TUGAS" && r.AwalDinas.Date <= cur && cur <= r.AkhirDinas.Date);
                        if (isTugas)
                        {
                            bool isWorkDay = (oneSummary.DailyCategories.TryGetValue(cur, out var cat) && cat == "WORK")
                                || (oneSummary.DailyStatuses.TryGetValue(cur, out var dayStatus) && !string.IsNullOrEmpty(dayStatus) && (dayStatus.StartsWith("0") || dayStatus.StartsWith("1") || dayStatus.Contains("IC_") || dayStatus == "Tugas" || dayStatus == "TGS" || dayStatus == "SIANG" || dayStatus == "MALAM"));
                            if (isWorkDay)
                            {
                                overlappingTugasDays++;
                            }
                        }
                    }
                }
                int finalOnsite = Math.Max(0, baseWorkDays - overlappingTugasDays);
                return (finalOnsite, true, true);
            }

            int onsite = totalDaysInMonth;
            bool hasRoster = false;

            if (relevantRosters != null && relevantRosters.Count > 0)
            {
                hasRoster = true;
                int computedOnsite = 0;
                for (var cur = effectiveStart.Date; cur <= monthEnd.Date; cur = cur.AddDays(1))
                {
                    bool isTugas = relevantRosters.Any(r => r.TipeRoster == "TUGAS" && r.AwalDinas.Date <= cur && cur <= r.AkhirDinas.Date);
                    if (!isTugas)
                    {
                        bool isDinas = relevantRosters.Any(r => r.TipeRoster != "TUGAS" && r.AwalDinas.Date <= cur && cur <= r.AkhirDinas.Date);
                        if (isDinas)
                        {
                            computedOnsite++;
                        }
                    }
                }
                onsite = Math.Min(computedOnsite, totalDaysInMonth);
            }
            else if (effectiveStart > monthStart)
            {
                hasRoster = true;
                onsite = Math.Min((monthEnd.Date - effectiveStart.Date).Days + 1, totalDaysInMonth);
            }

            return (onsite, hasRoster, false);
        }

        private static bool IsClosedStatus(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            var trimmed = s.Trim();
            return trimmed.Equals("Closed", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Close", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Selesai", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Complete", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<List<ActionPlanSummaryItem>> GetMonthlyActionPlansAsync(int year, int month)
        {
            var cache = HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"MonthlyActionPlansSummary_{year}_{month}";
            if (cache.TryGetValue(cacheKey, out List<ActionPlanSummaryItem>? cached) && cached != null)
            {
                return cached;
            }

            var startOfMonth = new DateTime(year, month, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);

            var list = await _context.ActionPlans
                .AsNoTracking()
                .Where(a => !a.IsDeleted && (
                    (a.Tanggal >= startOfMonth && a.Tanggal <= endOfMonth) ||
                    (a.CreatedAt >= startOfMonth && a.CreatedAt <= endOfMonth)
                ))
                .Select(a => new ActionPlanSummaryItem
                {
                    Nik = a.Nik,
                    NikPic = a.NikPic,
                    NikPja = a.NikPja,
                    Departemen = a.Departemen,
                    DepartemenPic = a.DepartemenPic,
                    DepartemenPja = a.DepartemenPja,
                    PerusahaanId = a.PerusahaanId,
                    Status = a.Status
                })
                .ToListAsync();

            cache.Set(cacheKey, list, TimeSpan.FromMinutes(5));
            return list;
        }

        private static readonly HashSet<string> CoreCompanyNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "PT PELAYARAN GANESHA LAUTJAYA",
            "PT SUCOFINDO",
            "PT KALIMANTAN PRIMA PERSADA",
            "PT ELA SANGATTA",
            "PT ADHITAMA WIJAYA PERKASA",
            "PT TUNAS JAYA PERKASA",
            "PT SEMESTA MANDIRI INDONESIA",
            "PT BANDANG MINING COAL",
            "PT ORICA MINING SERVICE",
            "PT DIVA CAHAYA SEJAHTERA",
            "PT UNGGUL DINAMIKA UTAMA",
            "PT REZEKI BORNEO SEBUKU",
            "PT DAHANA",
            "PT MEGA GLOBAL ENERGY",
            "PT BERLIAN DUTA ENERGI",
            "PT SAMUDERA MAJU PERKASA",
            "PT GRAHA PRIMA ENERGI",
            "PT KARUNIA ARMADA INDONESIA"
        };

        private static HashSet<int> GetCompanyDirectParents(int cid, IEnumerable<PerusahaanView> allCompanies, IEnumerable<PerusahaanHierarchyRelationView> relations)
        {
            var parents = new HashSet<int>();
            var directParentId = allCompanies.FirstOrDefault(c => c.PerusahaanId == cid)?.PerusahaanIndukId;
            if (directParentId.HasValue && directParentId.Value > 0)
            {
                parents.Add(directParentId.Value);
            }
            foreach (var r in relations)
            {
                if (r.ChildCompanyId == cid && r.ParentCompanyId.HasValue && r.ParentCompanyId.Value > 0)
                {
                    parents.Add(r.ParentCompanyId.Value);
                }
            }
            return parents;
        }

        private static HashSet<int> GetCompanyAncestors(int cid, IEnumerable<PerusahaanView> allCompanies, IEnumerable<PerusahaanHierarchyRelationView> relations)
        {
            var ancestors = new HashSet<int>();
            var queue = new Queue<int>();
            var direct = GetCompanyDirectParents(cid, allCompanies, relations);
            foreach (var p in direct)
            {
                if (ancestors.Add(p))
                {
                    queue.Enqueue(p);
                }
            }
            while (queue.Count > 0)
            {
                var curr = queue.Dequeue();
                var pList = GetCompanyDirectParents(curr, allCompanies, relations);
                foreach (var p in pList)
                {
                    if (ancestors.Add(p))
                    {
                        queue.Enqueue(p);
                    }
                }
            }
            return ancestors;
        }

        private static HashSet<int> GetCompanyDescendants(int cid, IEnumerable<PerusahaanView> allCompanies, IEnumerable<PerusahaanHierarchyRelationView> relations)
        {
            var descendants = new HashSet<int>();
            var queue = new Queue<int>();
            queue.Enqueue(cid);

            while (queue.Count > 0)
            {
                var curr = queue.Dequeue();
                var childrenFromParentId = allCompanies.Where(c => c.PerusahaanIndukId == curr).Select(c => c.PerusahaanId);
                var childrenFromRelations = relations.Where(r => r.ParentCompanyId == curr && r.ChildCompanyId.HasValue).Select(r => r.ChildCompanyId!.Value);
                var allChildren = childrenFromParentId.Concat(childrenFromRelations).Distinct();

                foreach (var childId in allChildren)
                {
                    if (childId != cid && descendants.Add(childId))
                    {
                        queue.Enqueue(childId);
                    }
                }
            }

            return descendants;
        }

        private static bool CheckIsCompanyParent(int cid, IEnumerable<PerusahaanView> allCompanies, IEnumerable<PerusahaanHierarchyRelationView> relations)
        {
            var comp = allCompanies.FirstOrDefault(c => c.PerusahaanId == cid);
            if (comp != null)
            {
                if (!string.IsNullOrEmpty(comp.NamaPerusahaan) && CoreCompanyNames.Contains(comp.NamaPerusahaan))
                {
                    return true;
                }
                if (comp.TipePerusahaanId == 2)
                {
                    return true;
                }
            }
            var desc = GetCompanyDescendants(cid, allCompanies, relations);
            return desc.Count > 0;
        }

        private static HashSet<int> BuildCompanyHierarchyScope(int rootCompanyId, IEnumerable<PerusahaanView> allCompanies, IEnumerable<PerusahaanHierarchyRelationView> relations)
        {
            var scope = new HashSet<int> { rootCompanyId };
            var ancestors = GetCompanyAncestors(rootCompanyId, allCompanies, relations);
            var descendants = GetCompanyDescendants(rootCompanyId, allCompanies, relations);

            foreach (var d in descendants)
            {
                scope.Add(d);
            }

            bool isParent = CheckIsCompanyParent(rootCompanyId, allCompanies, relations);
            if (isParent)
            {
                var myParents = GetCompanyDirectParents(rootCompanyId, allCompanies, relations);
                var compList = allCompanies.ToList();

                foreach (var other in compList)
                {
                    int otherId = other.PerusahaanId;
                    if (otherId == rootCompanyId || ancestors.Contains(otherId))
                    {
                        continue;
                    }

                    if (CheckIsCompanyParent(otherId, allCompanies, relations))
                    {
                        var otherParents = GetCompanyDirectParents(otherId, allCompanies, relations);
                        var otherAncestors = GetCompanyAncestors(otherId, allCompanies, relations);

                        if (!ancestors.Contains(otherId) && !otherAncestors.Contains(rootCompanyId))
                        {
                            bool sharesParent = myParents.Overlaps(otherParents);
                            if (sharesParent || (myParents.Count == 0 && otherParents.Count == 0))
                            {
                                scope.Add(otherId);
                            }
                        }
                    }
                }
            }

            // Strictly ensure no ancestors can ever be seen by child
            foreach (var a in ancestors)
            {
                scope.Remove(a);
            }

            return scope;
        }

        private async Task<(int? companyId, HashSet<int> allowedCompanyIds)> ResolveCompanyScopeAsync()
        {
            var compIdStr = User.FindFirst("CompanyId")?.Value;
            int? companyId = int.TryParse(compIdStr, out int cid) && cid > 0 ? cid : (int?)null;
            var userNik = User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
                          ?? User.FindFirst("Nrp")?.Value 
                          ?? User.Identity?.Name;

            // Fallback: Jika claim CompanyId tidak ada atau 0, lakukan lookup berdasarkan NIK pengguna
            if (!companyId.HasValue || companyId.Value <= 0)
            {
                if (!string.IsNullOrEmpty(userNik))
                {
                    var myKaryawan = await _context.Karyawans.AsNoTracking().FirstOrDefaultAsync(k => k.NoNik == userNik && k.StatusAktif);
                    if (myKaryawan != null && myKaryawan.IdPerusahaan > 0)
                    {
                        companyId = myKaryawan.IdPerusahaan;
                    }
                }
            }

            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isOwnerRole = string.Equals(roleClaim, "Owner", StringComparison.OrdinalIgnoreCase);
            var isTopCompany = companyId.HasValue && companyId.Value == 1; // 1 = PT INDEXIM COALINDO (Parent Tertinggi Tambang)
            var isAdmin = User.IsInRole("Admin") || string.Equals(userNik, "24051940986", StringComparison.OrdinalIgnoreCase);
            bool isTopParent = isAdmin || isOwnerRole || isTopCompany;

            if (isAdmin)
            {
                companyId = null;
            }

            // Exclude companies that should not be part of the SAP system at all
            var allCompanies = await _context.Perusahaans
                .Where(p => p.StatusAktif && !ExcludedCompanies.Ids.Contains(p.PerusahaanId))
                .ToListAsync();
            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();

            var allowedCompanyIds = new HashSet<int>();
            if (isTopParent)
            {
                // Top parent (Admin, Role Owner, PT Indexim Coalindo) BISA MELIHAT SELURUH PERUSAHAAN (semua child/mitra)
                allowedCompanyIds = allCompanies.Select(p => p.PerusahaanId).ToHashSet();
            }
            else if (companyId.HasValue)
            {
                // If the user's own company is excluded, return empty scope
                if (ExcludedCompanies.IsExcluded(companyId.Value))
                {
                    return (companyId, allowedCompanyIds);
                }

                // Child company / Maincon / Subcon:
                // Menyesuaikan hierarki: melihat dirinya sendiri dan seluruh descendants (child-nya),
                // tetapi TIDAK BISA melihat parent di atasnya
                allowedCompanyIds = BuildCompanyHierarchyScope(companyId.Value, allCompanies, relations);
            }

            return (companyId, allowedCompanyIds);
        }

        private async Task<(int? companyId, HashSet<int> allowedCompanyIds)> ResolveMapCompanyScopeAsync()
        {
            var compIdStr = User.FindFirst("CompanyId")?.Value;
            int? companyId = int.TryParse(compIdStr, out int cid) && cid > 0 ? cid : (int?)null;
            var isAdmin = User.IsInRole("Admin");

            // For map, ONLY Admins can see all.
            // Non-admins (including isSafetyRole) can only see their own company and children.
            if (isAdmin)
            {
                companyId = null;
            }

            var allCompanies = await _context.Perusahaans
                .Where(p => p.StatusAktif && !ExcludedCompanies.Ids.Contains(p.PerusahaanId))
                .ToListAsync();
            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();

            var allowedCompanyIds = new HashSet<int>();
            if (companyId.HasValue)
            {
                if (ExcludedCompanies.IsExcluded(companyId.Value))
                {
                    return (companyId, allowedCompanyIds);
                }

                allowedCompanyIds.Add(companyId.Value);

                void GetDescendants(int parentId)
                {
                    var childrenFromParentId = allCompanies.Where(c => c.PerusahaanIndukId == parentId).Select(c => c.PerusahaanId).ToList();
                    var childrenFromRelations = relations.Where(r => r.ParentCompanyId == parentId && r.ChildCompanyId.HasValue).Select(r => r.ChildCompanyId!.Value).ToList();
                    var children = childrenFromParentId.Concat(childrenFromRelations).Distinct().ToList();

                    foreach (var childId in children)
                    {
                        if (allowedCompanyIds.Add(childId))
                        {
                            GetDescendants(childId);
                        }
                    }
                }

                GetDescendants(companyId.Value);
            }

            return (companyId, allowedCompanyIds);
        }

        [HttpGet]
        public async Task<IActionResult> GetDepartmentEmployees(int companyId, string departmentName)
        {
            var (scopeCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            if (scopeCompanyId.HasValue && !allowedCompanyIds.Contains(companyId))
            {
                return Forbid();
            }

            var result = await GetEmployeesComplianceData(companyId, departmentName, null, null, scopeCompanyId);
            return Json(result);
        }

        private static readonly string[] PotentialSupervisorKeywords = new[] {
            "SUPERVISOR", "FOREMAN", "SUPERINTENDENT", "MANAGER", "OFFICER", "ENGINEER", 
            "PLANNER", "SURVEYOR", "INSPECTOR", "SPECIALIST", "LEADER", "CHIEF", "COORDINATOR"
        };

        private static readonly string[] NonStaffJobKeywords = new[] {
            "COOK", "CHEF", "OPERATOR", "DRIVER", "HELPER", "CREW", "CLEANER", "OFFICE BOY", 
            "SECURITY", "SATPAM", "WAITER", "MEKANIK", "MECHANIC", "WELDER", "TYRE", "TIRE", 
            "FUELMAN", "LUBEMAN", "DRILLER", "BLASTER", "RIGGER", "SCAFFOLDER", "JANITOR", "LABOR", "PEKERJA", "NON STAFF"
        };

        public static bool IsPotentialSupervisorNonSap(string? jobExisting, string? jobStandar, string? katPengawas, string? alasanZero, bool isTargetSap)
        {
            if (isTargetSap) return false;
            var jobStr = (jobExisting ?? "").ToUpperInvariant();
            var jobStdStr = (jobStandar ?? "").ToUpperInvariant();
            var alasanStr = (alasanZero ?? "").ToUpperInvariant();
            var katStr = (katPengawas ?? "").ToUpperInvariant();

            // 1. Pengecualian mutlak: Jika posisi riil / standarnya adalah Non-Staff (CREW, Operator, dll) atau alasan target 0 adalah NST, BUKAN anomali pengawas!
            if (jobStdStr.Contains("NON STAFF") ||
                alasanStr.Contains("NST") ||
                alasanStr.Contains("NON TARGET") ||
                NonStaffJobKeywords.Any(kw => jobStr.Contains(kw) || jobStdStr.Contains(kw)))
            {
                return false;
            }

            // 2. Cek apakah jabatan riil atau jabatan standarnya masuk daftar kata kunci pengawas struktural
            if (PotentialSupervisorKeywords.Any(kw => jobStr.Contains(kw) || jobStdStr.Contains(kw)))
            {
                return true;
            }

            // 3. Jika kategori pengawas di master bernilai pengawas operasional dan di-override NON SAP
            if (katStr.Contains("PENGAWAS") && (alasanStr.Contains("OVERRIDE") || katStr.Contains("NON SAP")))
            {
                return true;
            }

            return false;
        }

        public static bool IsNonStaffTargetedSap(string? jobExisting, string? jobStandar, string? katPengawas, bool isTargetSap)
        {
            if (!isTargetSap) return false;
            var jobStr = (jobExisting ?? "").ToUpperInvariant();
            var jobStdStr = (jobStandar ?? "").ToUpperInvariant();
            
            // Jika ada kata pengawas struktural, bukan anomali non-staf
            if (PotentialSupervisorKeywords.Any(kw => jobStr.Contains(kw) || jobStdStr.Contains(kw)))
                return false;

            // Jika ada kata non-staf / pelaksana lapangan
            if (NonStaffJobKeywords.Any(kw => jobStr.Contains(kw) || jobStdStr.Contains(kw)))
                return true;

            return false;
        }

        private async Task<List<dynamic>> GetEmployeesComplianceData(int companyId, string? departmentNameFilter = null, int? year = null, int? month = null, int? parentIdFilter = null, bool includeNonTarget = false)
        {
            var selectedYear = year ?? DateTime.Today.Year;
            var selectedMonth = month ?? DateTime.Today.Month;
            
            var cache = HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"EmployeesComplianceData_{companyId}_{departmentNameFilter ?? "All"}_{selectedYear}_{selectedMonth}_{parentIdFilter ?? 0}_{(includeNonTarget ? "WithNonTarget" : "TargetOnly")}";
            
            bool forceRefresh = HttpContext.Request.Query.ContainsKey("refresh") && 
                               string.Equals(HttpContext.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);

            if (!forceRefresh && cache.TryGetValue(cacheKey, out List<dynamic>? cachedResult) && cachedResult != null)
            {
                return cachedResult;
            }

            // Set transaction isolation level to READ UNCOMMITTED to prevent deadlocks/timeouts on heavy tables
            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            // Block excluded companies
            if (ExcludedCompanies.IsExcluded(companyId))
            {
                return new List<dynamic>();
            }

            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);

            var deptKaryawans = await (from k in _context.Karyawans
                                      join p in _context.Personals on k.IdPersonal equals p.IdPersonal
                                      join d in _context.Departemens on k.IdDepartemen equals d.DepartemenId into dg
                                      from d in dg.DefaultIfEmpty()
                                      join j in _context.Jabatans on k.IdJabatan equals j.JabatanId into jg
                                      from j in jg.DefaultIfEmpty()
                                      where k.IdPerusahaan == companyId && k.StatusAktif == true
                                         && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonth)
                                      select new {
                                          k.IdKaryawan,
                                          k.NoNik,
                                          k.TanggalMasuk,
                                          NamaLengkap = p.NamaLengkap,
                                          NamaDepartemen = d != null ? d.NamaDepartemen : "General",
                                          NamaJabatan = j != null ? j.NamaJabatan : "Staff/Operator",
                                          PerusahaanNodeId = k.PerusahaanNodeId
                                      }).ToListAsync();

            if (parentIdFilter.HasValue && parentIdFilter.Value > 0)
            {
                var allCompanies = await _context.Perusahaans.AsNoTracking().ToListAsync();
                var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();

                var currentCompany = allCompanies.FirstOrDefault(c => c.PerusahaanId == companyId);
                if (currentCompany != null)
                {
                    var parents = new HashSet<int>();
                    if (currentCompany.PerusahaanIndukId.HasValue && currentCompany.PerusahaanIndukId.Value > 0)
                    {
                        parents.Add(currentCompany.PerusahaanIndukId.Value);
                    }
                    var relParents = relations
                        .Where(r => r.ChildCompanyId == companyId && r.ParentCompanyId.HasValue && r.ParentIsActive == true)
                        .Select(r => r.ParentCompanyId!.Value);
                    foreach (var pId in relParents)
                    {
                        parents.Add(pId);
                    }

                    if (parents.Count > 1 && parentIdFilter.Value != companyId)
                    {
                        var relasiIds = relations
                            .Where(r => r.ChildCompanyId == companyId && (r.ParentCompanyId == parentIdFilter.Value || r.RelasiId == parentIdFilter.Value))
                            .Select(r => r.RelasiId)
                            .Where(id => id.HasValue)
                            .Select(id => id!.Value)
                            .ToList();

                        var allowedNodeIds = new HashSet<int> { parentIdFilter.Value };
                        foreach (var relId in relasiIds)
                        {
                            allowedNodeIds.Add(relId);
                        }

                        deptKaryawans = deptKaryawans
                            .Where(k => k.PerusahaanNodeId.HasValue && allowedNodeIds.Contains(k.PerusahaanNodeId.Value))
                            .ToList();
                    }
                }
            }

            var targetMappingCompany = await _context.KaryawanJabatanMappings
                .AsNoTracking()
                .Where(m => m.PerusahaanId == companyId)
                .ToListAsync();

            var mappingsDict = targetMappingCompany.ToDictionary(m => m.KaryawanId);

            var deptKaryawansFiltered = deptKaryawans.Where(k => 
                departmentNameFilter == null || string.Equals(k.NamaDepartemen ?? "General", departmentNameFilter, StringComparison.OrdinalIgnoreCase)
            ).ToList();

            // MTD: filter by startOfMonth and endOfMonth based on employee NIKs
            var employeeNiks = deptKaryawansFiltered
                .Select(k => k.NoNik)
                .Where(nik => !string.IsNullOrWhiteSpace(nik))
                .Select(nik => nik.Trim())
                .ToList();

            var hazards = new List<string>();
            var hazardsClosed = new List<string>();
            var actionPlansAll = new List<string>();
            var actionPlansClosed = new List<string>();
            var inspections = new List<string>();
            var safetyTalks = new List<string>();
            var p5ms = new List<string>();
            var coachings = new List<string>();
            var observations = new List<string>();
            var reportsByNik = new Dictionary<string, List<SapReportTimestampItem>>(StringComparer.OrdinalIgnoreCase);

            // isClosedStatus check is handled by static IsClosedStatus

            List<ActionPlanSummaryItem> rawActionPlansList = new();

            if (employeeNiks.Count > 0)
            {
                var employeeNiksSet = new HashSet<string>(employeeNiks, StringComparer.OrdinalIgnoreCase);
                var reqCacheKey = $"MonthlyData_WithCloseRate_{selectedYear}_{selectedMonth}";

                List<string> dbHazards, dbHazardsClosed, dbInspections, dbSafetyTalks, dbP5ms, allCoachings, dbObservations;
                List<SapReportTimestampItem> allTimeline;

                if (HttpContext.Items[reqCacheKey] is MonthlyComplianceCacheData cachedData)
                {
                    dbHazards = cachedData.Hazards;
                    dbHazardsClosed = cachedData.HazardsClosed;
                    rawActionPlansList = cachedData.ActionPlansRaw;
                    dbInspections = cachedData.Inspections;
                    dbSafetyTalks = cachedData.SafetyTalks;
                    dbP5ms = cachedData.P5ms;
                    allCoachings = cachedData.Coachings;
                    dbObservations = cachedData.Observations;
                    allTimeline = cachedData.AllReportsTimeline ?? new List<SapReportTimestampItem>();
                }
                else
                {
                    var rawHazards = (await _context.HazardReports
                        .Where(h => !h.IsDeleted && h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth && h.Nik != null)
                        .Select(h => new { Nik = h.Nik.Trim(), h.Tanggal, h.Waktu, h.Lokasi, h.StatusTemuan, Temuan = h.Temuan.Substring(0, 100) })
                        .Distinct()
                        .ToListAsync());

                    dbHazards = rawHazards.Select(h => h.Nik).ToList();
                    dbHazardsClosed = rawHazards.Where(h => IsClosedStatus(h.StatusTemuan)).Select(h => h.Nik).ToList();

                    rawActionPlansList = await GetMonthlyActionPlansAsync(selectedYear, selectedMonth);

                    var rawInspections = (await _context.Inspections
                        .Where(i => !i.IsDeleted && i.Tanggal >= startOfMonth && i.Tanggal <= endOfMonth && i.Nik != null)
                        .Select(i => new { Nik = i.Nik.Trim(), i.Tanggal, i.Waktu })
                        .Distinct()
                        .ToListAsync());

                    dbInspections = rawInspections.Select(i => i.Nik).ToList();

                    var rawSafetyTalks = await _context.SafetyTalks
                        .Where(s => !s.IsDeleted && s.Tanggal >= startOfMonth && s.Tanggal <= endOfMonth && s.Nik != null)
                        .Select(s => new { Nik = s.Nik.Trim(), s.Tanggal, s.Waktu })
                        .Distinct()
                        .ToListAsync();

                    dbSafetyTalks = rawSafetyTalks.Select(s => s.Nik).ToList();

                    var rawP5ms = (await _context.P5ms
                        .Where(p => !p.IsDeleted && p.Tanggal >= startOfMonth && p.Tanggal <= endOfMonth && p.Nik != null)
                        .Select(p => new { Nik = p.Nik.Trim(), p.Tanggal, p.Waktu })
                        .Distinct()
                        .ToListAsync());

                    dbP5ms = rawP5ms.Select(p => p.Nik).ToList();

                    var coachingCreators = (await _context.Coachings
                        .Where(c => !c.IsDeleted && c.CreatedAt >= startOfMonth && c.CreatedAt <= endOfMonth && c.Nik != null)
                        .Select(c => new { Nik = c.Nik.Trim(), c.Tanggal, c.Waktu })
                        .Distinct()
                        .ToListAsync());

                    var coachingParticipants = (await _context.CoachingParticipants
                        .Where(p => p.Coaching != null && !p.Coaching.IsDeleted && p.Coaching.CreatedAt >= startOfMonth && p.Coaching.CreatedAt <= endOfMonth && p.Nik != null)
                        .Select(p => new { Nik = p.Nik.Trim(), p.CoachingId })
                        .Distinct()
                        .ToListAsync())
                        .Select(p => p.Nik)
                        .ToList();

                    allCoachings = coachingCreators.Select(c => c.Nik).Concat(coachingParticipants).ToList();

                    var rawObservations = (await _context.Observations
                        .Where(o => !o.IsDeleted && o.CreatedAt >= startOfMonth && o.CreatedAt <= endOfMonth && o.Nik != null)
                        .Select(o => new { Nik = o.Nik.Trim(), Date = o.Date, o.KegiatanYangDiamati })
                        .Distinct()
                        .ToListAsync());

                    dbObservations = rawObservations.Select(o => o.Nik).ToList();

                    allTimeline = new List<SapReportTimestampItem>();
                    foreach (var h in rawHazards)
                    {
                        if (!string.IsNullOrEmpty(h.Nik)) allTimeline.Add(new SapReportTimestampItem { Nik = h.Nik, Timestamp = h.Tanggal.Date.Add(h.Waktu), Tipe = "H" });
                    }
                    foreach (var i in rawInspections)
                    {
                        if (!string.IsNullOrEmpty(i.Nik)) allTimeline.Add(new SapReportTimestampItem { Nik = i.Nik, Timestamp = i.Tanggal.Date.Add(i.Waktu), Tipe = "I" });
                    }
                    foreach (var s in rawSafetyTalks)
                    {
                        if (!string.IsNullOrEmpty(s.Nik)) allTimeline.Add(new SapReportTimestampItem { Nik = s.Nik, Timestamp = s.Tanggal.Date.Add(s.Waktu), Tipe = "ST" });
                    }
                    foreach (var p in rawP5ms)
                    {
                        if (!string.IsNullOrEmpty(p.Nik)) allTimeline.Add(new SapReportTimestampItem { Nik = p.Nik, Timestamp = p.Tanggal.Date.Add(p.Waktu), Tipe = "P5M" });
                    }
                    foreach (var c in coachingCreators)
                    {
                        if (!string.IsNullOrEmpty(c.Nik)) allTimeline.Add(new SapReportTimestampItem { Nik = c.Nik, Timestamp = c.Tanggal.Date.Add(c.Waktu), Tipe = "C" });
                    }
                    foreach (var o in rawObservations)
                    {
                        if (!string.IsNullOrEmpty(o.Nik)) allTimeline.Add(new SapReportTimestampItem { Nik = o.Nik, Timestamp = o.Date, Tipe = "O" });
                    }

                    HttpContext.Items[reqCacheKey] = new MonthlyComplianceCacheData
                    {
                        Hazards = dbHazards,
                        HazardsClosed = dbHazardsClosed,
                        ActionPlansRaw = rawActionPlansList,
                        Inspections = dbInspections,
                        SafetyTalks = dbSafetyTalks,
                        P5ms = dbP5ms,
                        Coachings = allCoachings,
                        Observations = dbObservations,
                        AllReportsTimeline = allTimeline
                    };
                }

                hazards = dbHazards.Where(n => n != null && employeeNiksSet.Contains(n)).ToList();
                hazardsClosed = dbHazardsClosed.Where(n => n != null && employeeNiksSet.Contains(n)).ToList();
                inspections = dbInspections.Where(n => n != null && employeeNiksSet.Contains(n)).ToList();
                safetyTalks = dbSafetyTalks.Where(n => n != null && employeeNiksSet.Contains(n)).ToList();
                p5ms = dbP5ms.Where(n => n != null && employeeNiksSet.Contains(n)).ToList();
                coachings = allCoachings.Where(n => n != null && employeeNiksSet.Contains(n)).ToList();
                observations = dbObservations.Where(n => n != null && employeeNiksSet.Contains(n)).ToList();

                reportsByNik = allTimeline
                    .Where(r => r.Nik != null && employeeNiksSet.Contains(r.Nik))
                    .GroupBy(r => r.Nik, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Timestamp).ToList(), StringComparer.OrdinalIgnoreCase);
            }

            var rosters = await _context.Rosters
                .Where(r => employeeNiks.Contains(r.Nik))
                .ToListAsync();
            var rostersByNik = rosters
                .GroupBy(r => r.Nik, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var indeximRosterSummaries = await _indeximRosterService.GetIndeximRosterSummariesAsync(selectedYear, selectedMonth);

            var result = new List<dynamic>();
            foreach (var k in deptKaryawansFiltered)
            {
                var nik = (k.NoNik ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(nik)) continue;

                // MTD target = monthly target directly from mapping view
                int hTar = 0, insTar = 0, stTar = 0, obsTar = 0, cTar = 0, p5mTar = 1;
                string jabatanName = "-";
                KaryawanJabatanMappingPreviewView? m = null;
                if (mappingsDict.TryGetValue(k.IdKaryawan, out var foundMapping))
                {
                    m = foundMapping;
                    hTar = m.TargetHazardReport ?? 2;
                    insTar = m.TargetInspeksi ?? 1;
                    stTar = m.TargetSafetyTalk ?? 1;
                    obsTar = m.TargetObservasi ?? 0;
                    cTar = m.TargetCoaching ?? 0;
                    jabatanName = m.NamaJabatanStandar ?? m.NamaJabatanExisting ?? "-";
                }

                bool isTargetSap = (hTar + insTar + stTar + obsTar + cTar > 0);
                bool isPotentialSupervisorNonSap = !isTargetSap && IsPotentialSupervisorNonSap(m?.NamaJabatanExisting ?? k.NamaJabatan, m?.NamaJabatanStandar, m?.KategoriPengawas, m?.AlasanTargetZero, isTargetSap);
                bool isNonStaffTargetedSap = isTargetSap && IsNonStaffTargetedSap(m?.NamaJabatanExisting ?? k.NamaJabatan, m?.NamaJabatanStandar, m?.KategoriPengawas, isTargetSap);

                if (!includeNonTarget && !isTargetSap)
                {
                    continue;
                }

                int totalDaysInMonth = DateTime.DaysInMonth(selectedYear, selectedMonth);

                DateTime effectiveEmpStart = (k.TanggalMasuk.HasValue && k.TanggalMasuk.Value > startOfMonth)
                    ? k.TanggalMasuk.Value
                    : startOfMonth;

                var relevantRosters = (rostersByNik.TryGetValue(nik, out var empRosters) && empRosters != null)
                    ? empRosters.Where(r => r.AwalDinas.Date <= endOfMonth.Date && (r.AkhirCuti.Date >= startOfMonth.Date || r.AkhirDinas.Date >= startOfMonth.Date)).ToList()
                    : null;

                var (onsiteDays, hasRoster, isOneSync) = ComputeEmployeeOnsiteDays(
                    companyId,
                    nik,
                    effectiveEmpStart,
                    startOfMonth,
                    endOfMonth,
                    totalDaysInMonth,
                    relevantRosters,
                    indeximRosterSummaries);

                double ratio = hasRoster ? Math.Min(1.0, (double)onsiteDays / totalDaysInMonth) : 1.0;

                int ScaleTarget(int baseTarget, double rat, int daysOnsite)
                {
                    if (baseTarget == 0) return 0;
                    if (daysOnsite == 0) return 0;
                    int scaled = (int)Math.Round(baseTarget * Math.Min(1.0, rat), MidpointRounding.AwayFromZero);
                    return Math.Min(baseTarget, Math.Max(scaled, 1));
                }

                int mtdTgtH = (isTargetSap && hasRoster) ? ScaleTarget(hTar, ratio, onsiteDays) : (isTargetSap ? hTar : 0);
                int mtdTgtI = (isTargetSap && hasRoster) ? ScaleTarget(insTar, ratio, onsiteDays) : (isTargetSap ? insTar : 0);
                int mtdTgtST = (isTargetSap && hasRoster) ? ScaleTarget(stTar, ratio, onsiteDays) : (isTargetSap ? stTar : 0);
                int mtdTgtO = (isTargetSap && hasRoster) ? ScaleTarget(obsTar, ratio, onsiteDays) : (isTargetSap ? obsTar : 0);
                int mtdTgtC = (isTargetSap && hasRoster) ? ScaleTarget(cTar, ratio, onsiteDays) : (isTargetSap ? cTar : 0);
                int mtdTgtP5 = isTargetSap ? p5mTar : 0;

                int mtdActH = hazards.Count(n => string.Equals(n, nik, StringComparison.OrdinalIgnoreCase));
                int mtdActHClosed = hazardsClosed.Count(n => string.Equals(n, nik, StringComparison.OrdinalIgnoreCase));

                // ==============================================================
                // CLOSE RATE DUAL ACCOUNTABILITY (50% Pelapor / 50% PIC Eksekutor)
                // ==============================================================
                // Pelapor: Karyawan telah memenuhi kewajiban pelaporan temuan K3 (100%).
                // PIC: Kewajiban tindak lanjut perbaikan temuan hingga tuntas/Closed.
                // Jika temuan masih Open / belum tuntas ditindaklanjuti oleh PIC,
                // kendala penutupan berada di sisi PIC (0%), sedangkan Pelapor bernilai 100%.

                // 1. SISI PEMBUAT / PELAPOR
                var empCreatedAp = rawActionPlansList.Where(a => !string.IsNullOrEmpty(a.Nik) && string.Equals(a.Nik.Trim(), nik, StringComparison.OrdinalIgnoreCase)).ToList();
                int crCreatedTotal = empCreatedAp.Count;
                int crCreatedClosed = empCreatedAp.Count(a => IsClosedStatus(a.Status));
                int crCreatedOpen = crCreatedTotal - crCreatedClosed;

                // 2. SISI YANG DITUJU (PIC / PJA)
                var empAssignedAp = rawActionPlansList.Where(a =>
                    (!string.IsNullOrEmpty(a.NikPic) && string.Equals(a.NikPic.Trim(), nik, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.NikPja) && string.Equals(a.NikPja.Trim(), nik, StringComparison.OrdinalIgnoreCase))
                ).ToList();

                int crAssignedTotal = empAssignedAp.Count;
                int crAssignedClosed = empAssignedAp.Count(a => IsClosedStatus(a.Status));

                int crTotalRelevantAp = crCreatedTotal + crAssignedTotal;
                int crTotalClosedAp = crCreatedClosed + crAssignedClosed;

                // Sisi Pelapor: Bernilai 100% karena kewajiban pelaporan temuan K3 telah tuntas
                double crCreatorScore = 100.0;

                // Sisi PIC Eksekutor: Menghitung persentase temuan yang sudah tuntas (Closed) di lapangan
                double crPicScore = crTotalRelevantAp > 0
                    ? Math.Min(100.0, Math.Max(0.0, Math.Round(((double)crTotalClosedAp / crTotalRelevantAp) * 100.0, 1)))
                    : 100.0;

                // 3. KOMBINASI DUAL ACCOUNTABILITY (50% Pelapor + 50% PIC Eksekutor)
                double empCloseRate = crTotalRelevantAp > 0
                    ? Math.Round((crCreatorScore * 0.50) + (crPicScore * 0.50), 1)
                    : 100.0;

                int crCreatedClosedFull = crCreatedClosed;
                int crCreatedClosedSelf = 0;

                int mtdActI = inspections.Count(n => string.Equals(n, nik, StringComparison.OrdinalIgnoreCase));
                int mtdActST = safetyTalks.Count(n => string.Equals(n, nik, StringComparison.OrdinalIgnoreCase));
                int mtdActO = observations.Count(n => string.Equals(n, nik, StringComparison.OrdinalIgnoreCase));
                int mtdActC = coachings.Count(n => string.Equals(n, nik, StringComparison.OrdinalIgnoreCase));
                int mtdActP5 = p5ms.Count(n => string.Equals(n, nik, StringComparison.OrdinalIgnoreCase));

                int totalActualAll = mtdActH + mtdActI + mtdActST + mtdActO + mtdActC + mtdActP5;

                int cappedActH = isTargetSap ? Math.Min(mtdActH, mtdTgtH) : mtdActH;
                int cappedActI = isTargetSap ? Math.Min(mtdActI, mtdTgtI) : mtdActI;
                int cappedActST = isTargetSap ? Math.Min(mtdActST, mtdTgtST) : mtdActST;
                int cappedActO = isTargetSap ? Math.Min(mtdActO, mtdTgtO) : mtdActO;
                int cappedActC = isTargetSap ? Math.Min(mtdActC, mtdTgtC) : mtdActC;

                int totalTgt = isTargetSap ? (mtdTgtH + mtdTgtI + mtdTgtST + mtdTgtO + mtdTgtC) : 0;
                int totalAct = isTargetSap ? (cappedActH + cappedActI + cappedActST + cappedActO + cappedActC) : totalActualAll;

                double compliance = isTargetSap 
                    ? (totalTgt > 0 ? Math.Round((double)totalAct / totalTgt * 100.0, 1) : 0)
                    : (totalActualAll > 0 ? 100.0 : 0.0);
                compliance = Math.Min(compliance, 100.0);

                bool isNewHire = k.TanggalMasuk.HasValue && k.TanggalMasuk.Value >= startOfMonth && k.TanggalMasuk.Value <= endOfMonth;
                string? tanggalMasukStr = k.TanggalMasuk.HasValue ? k.TanggalMasuk.Value.ToString("dd MMM yyyy") : null;

                DateTime? targetCompletionTime = null;
                DateTime? lastReportTime = null;

                if (reportsByNik.TryGetValue(nik, out var empTimeline) && empTimeline.Count > 0)
                {
                    lastReportTime = empTimeline.Last().Timestamp;

                    if (isTargetSap)
                    {
                        int cH = 0, cI = 0, cST = 0, cO = 0, cC = 0, cP5 = 0;
                        DateTime? dtH = null, dtI = null, dtST = null, dtO = null, dtC = null, dtP5 = null;

                        foreach (var rep in empTimeline)
                        {
                            if (rep.Tipe == "H") { cH++; if (cH == mtdTgtH && mtdTgtH > 0 && dtH == null) dtH = rep.Timestamp; }
                            else if (rep.Tipe == "I") { cI++; if (cI == mtdTgtI && mtdTgtI > 0 && dtI == null) dtI = rep.Timestamp; }
                            else if (rep.Tipe == "ST") { cST++; if (cST == mtdTgtST && mtdTgtST > 0 && dtST == null) dtST = rep.Timestamp; }
                            else if (rep.Tipe == "O") { cO++; if (cO == mtdTgtO && mtdTgtO > 0 && dtO == null) dtO = rep.Timestamp; }
                            else if (rep.Tipe == "C") { cC++; if (cC == mtdTgtC && mtdTgtC > 0 && dtC == null) dtC = rep.Timestamp; }
                            else if (rep.Tipe == "P5M") { cP5++; if (cP5 == mtdTgtP5 && mtdTgtP5 > 0 && dtP5 == null) dtP5 = rep.Timestamp; }
                        }

                        bool isAllTargetMet = (mtdTgtH == 0 || cH >= mtdTgtH) &&
                                              (mtdTgtI == 0 || cI >= mtdTgtI) &&
                                              (mtdTgtST == 0 || cST >= mtdTgtST) &&
                                              (mtdTgtO == 0 || cO >= mtdTgtO) &&
                                              (mtdTgtC == 0 || cC >= mtdTgtC) &&
                                              (mtdTgtP5 == 0 || cP5 >= mtdTgtP5);

                        if (isAllTargetMet)
                        {
                            var targetDates = new List<DateTime>();
                            if (mtdTgtH > 0 && dtH.HasValue) targetDates.Add(dtH.Value);
                            if (mtdTgtI > 0 && dtI.HasValue) targetDates.Add(dtI.Value);
                            if (mtdTgtST > 0 && dtST.HasValue) targetDates.Add(dtST.Value);
                            if (mtdTgtO > 0 && dtO.HasValue) targetDates.Add(dtO.Value);
                            if (mtdTgtC > 0 && dtC.HasValue) targetDates.Add(dtC.Value);
                            if (mtdTgtP5 > 0 && dtP5.HasValue) targetDates.Add(dtP5.Value);

                            if (targetDates.Count > 0)
                            {
                                targetCompletionTime = targetDates.Max();
                            }
                        }
                    }
                }

                DateTime completionOrLastReportTime = targetCompletionTime ?? lastReportTime ?? DateTime.MaxValue;
                string? completionTimeStr = targetCompletionTime.HasValue 
                    ? targetCompletionTime.Value.ToString("dd MMM HH:mm") 
                    : (lastReportTime.HasValue ? lastReportTime.Value.ToString("dd MMM HH:mm") : null);

                result.Add(new {
                    karyawanName = k.NamaLengkap,
                    nik = nik,
                    departmentName = k.NamaDepartemen,
                    jabatanName = jabatanName,
                    namaJabatanExisting = k.NamaJabatan,
                    namaJabatanStandar = m?.NamaJabatanStandar ?? jabatanName,
                    kategoriPengawas = m?.KategoriPengawas ?? "-",
                    kategoriMapping = m?.KategoriMapping ?? "-",
                    alasanTargetZero = m?.AlasanTargetZero ?? (!isTargetSap ? "Target SAP bernilai 0" : "-"),
                    isPotentialSupervisorNonSap = isPotentialSupervisorNonSap,
                    isNonStaffTargetedSap = isNonStaffTargetedSap,
                    companyId = companyId,
                    isTargetSap = isTargetSap,
                    isNonTarget = !isTargetSap,
                    isActivelyReporting = (totalActualAll > 0),
                    mtdTotalTarget = totalTgt,
                    mtdTotalActual = totalAct,
                    totalActualAll = totalActualAll,
                    complianceRate = compliance,
                    closeRate = empCloseRate,
                    crCreatorScore = crCreatorScore,
                    crPicScore = crPicScore,
                    crCreatedTotal = crCreatedTotal,
                    crCreatedClosedFull = crCreatedClosedFull,
                    crCreatedClosedSelf = crCreatedClosedSelf,
                    crCreatedOpen = crCreatedOpen,
                    crAssignedTotal = crAssignedTotal,
                    crAssignedClosed = crAssignedClosed,
                    closeRateEffectiveTotal = crAssignedTotal + crCreatedTotal,
                    closeRateEffectiveClosed = crAssignedClosed + crCreatedClosedFull + crCreatedClosedSelf,
                    onsiteDays = onsiteDays,
                    hasRoster = hasRoster,
                    isOneSync = isOneSync,
                    isNewHire = isNewHire,
                    tanggalMasukStr = tanggalMasukStr,
                    targetCompletionTime = targetCompletionTime,
                    lastReportTime = lastReportTime,
                    completionOrLastReportTime = completionOrLastReportTime,
                    completionTimeStr = completionTimeStr,
                    isTargetCompleted = targetCompletionTime.HasValue,
                    hazard = new { target = mtdTgtH, actual = mtdActH },
                    inspeksi = new { target = mtdTgtI, actual = mtdActI },
                    safetyTalk = new { target = mtdTgtST, actual = mtdActST },
                    observasi = new { target = mtdTgtO, actual = mtdActO },
                    coaching = new { target = mtdTgtC, actual = mtdActC },
                    p5m = new { target = mtdTgtP5, actual = mtdActP5 }
                });
            }

            var complianceResult = result.OrderByDescending(r => r.complianceRate).ToList();
            cache.Set(cacheKey, complianceResult, TimeSpan.FromMinutes(5));
            return complianceResult;
        }

        private async Task<GeoSafetyRadarViewModel> BuildGeoSafetyRadarDataAsync(int? companyId, HashSet<int> allowedCompanyIds, string? requestedGeoArea, bool includePhotos = false, int? year = null, int? month = null)
        {
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;
            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);

            var hazardPoints = new List<GeoSafetyPointViewModel>();
            var inspectionPoints = new List<GeoSafetyPointViewModel>();
            var p5mPoints = new List<GeoSafetyPointViewModel>();
            var safetyTalkPoints = new List<GeoSafetyPointViewModel>();

            var dbHazards = await _context.HazardReports
                .Where(h => !h.IsDeleted && (companyId == null || (h.PerusahaanId.HasValue && allowedCompanyIds.Contains(h.PerusahaanId.Value))) && h.Lokasi != null && h.Lokasi.Contains(",") && h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth)
            .Select(h => new { h.Id, h.Tanggal, h.Nama, h.Area, h.Lokasi, h.Temuan, h.TingkatResiko, h.StatusTemuan, h.FotoTemuan })
                .ToListAsync();

            foreach (var h in dbHazards)
            {
                if (TryParseCoordinates(h.Lokasi, out double lat, out double lon))
                {
                    hazardPoints.Add(new GeoSafetyPointViewModel
                    {
                        Id = h.Id,
                        Lat = lat,
                        Lon = lon,
                        Tanggal = h.Tanggal.ToString("dd MMM yyyy"),
                        Nama = h.Nama,
                        Area = h.Area,
                        Detail = h.Temuan,
                        Resiko = h.TingkatResiko ?? "Medium",
                        Status = h.StatusTemuan,
                        PhotoUrl = includePhotos ? NormalizeImagePath(h.FotoTemuan) : null
                    });
                }
            }

            var dbInspections = await _context.Inspections
                .Where(i => !i.IsDeleted && (companyId == null || (i.PerusahaanId.HasValue && allowedCompanyIds.Contains(i.PerusahaanId.Value))) && i.Lokasi != null && i.Lokasi.Contains(",") && i.Tanggal >= startOfMonth && i.Tanggal <= endOfMonth)
                .Select(i => new { i.Id, i.Tanggal, i.Nama, i.Area, i.Lokasi, i.JenisInspeksi, i.LampiranJson })
                .ToListAsync();

            foreach (var i in dbInspections)
            {
                if (TryParseCoordinates(i.Lokasi, out double lat, out double lon))
                {
                    inspectionPoints.Add(new GeoSafetyPointViewModel
                    {
                        Id = i.Id,
                        Lat = lat,
                        Lon = lon,
                        Tanggal = i.Tanggal.ToString("dd MMM yyyy"),
                        Nama = i.Nama,
                        Area = i.Area,
                        Detail = i.JenisInspeksi,
                        PhotoUrl = includePhotos ? ExtractFirstInspectionImageUrl(i.LampiranJson) : null
                    });
                }
            }

            var dbP5ms = await _context.P5ms
                .Where(p => !p.IsDeleted && (companyId == null || (p.PerusahaanId.HasValue && allowedCompanyIds.Contains(p.PerusahaanId.Value))) && p.Lokasi != null && p.Lokasi.Contains(",") && p.Tanggal >= startOfMonth && p.Tanggal <= endOfMonth)
                .Select(p => new { p.Id, p.Tanggal, p.Waktu, p.Nik, p.Nama, p.Area, p.Lokasi, p.Topik, p.Judul, p.Keterangan, p.FotoKegiatan })
                .ToListAsync();

            // P5M is stored per checklist item; group by one submission session to avoid duplicate map markers.
            var groupedP5ms = dbP5ms
                .GroupBy(p => new
                {
                    Date = p.Tanggal.Date,
                    p.Waktu,
                    p.Nik,
                    p.Nama,
                    p.Area,
                    p.Lokasi,
                    p.Topik,
                    p.Judul,
                    p.Keterangan,
                    p.FotoKegiatan
                })
                .Select(g => g.OrderByDescending(x => x.Id).First())
                .ToList();

            foreach (var p in groupedP5ms)
            {
                if (TryParseCoordinates(p.Lokasi, out double lat, out double lon))
                {
                    p5mPoints.Add(new GeoSafetyPointViewModel
                    {
                        Id = p.Id,
                        Lat = lat,
                        Lon = lon,
                        Tanggal = p.Tanggal.ToString("dd MMM yyyy"),
                        Nama = p.Nama,
                        Area = p.Area,
                        Detail = !string.IsNullOrWhiteSpace(p.Topik)
                            ? p.Topik
                            : (!string.IsNullOrWhiteSpace(p.Judul) ? p.Judul : p.Keterangan),
                        PhotoUrl = includePhotos ? NormalizeImagePath(p.FotoKegiatan) : null
                    });
                }
            }

            var dbSafetyTalks = await _context.SafetyTalks
                .Where(s => !s.IsDeleted && (companyId == null || (s.PerusahaanId.HasValue && allowedCompanyIds.Contains(s.PerusahaanId.Value))) && s.Lokasi != null && s.Lokasi.Contains(",") && s.Tanggal >= startOfMonth && s.Tanggal <= endOfMonth)
                .Select(s => new { s.Id, s.Tanggal, s.Nama, s.Area, s.Lokasi, s.Judul, s.Keterangan, s.FotoKegiatan })
                .ToListAsync();

            foreach (var s in dbSafetyTalks)
            {
                if (TryParseCoordinates(s.Lokasi, out double lat, out double lon))
                {
                    safetyTalkPoints.Add(new GeoSafetyPointViewModel
                    {
                        Id = s.Id,
                        Lat = lat,
                        Lon = lon,
                        Tanggal = s.Tanggal.ToString("dd MMM yyyy"),
                        Nama = s.Nama,
                        Area = s.Area,
                        Detail = !string.IsNullOrWhiteSpace(s.Judul) ? s.Judul : s.Keterangan,
                        PhotoUrl = includePhotos ? NormalizeImagePath(s.FotoKegiatan) : null
                    });
                }
            }

            var geoAreaOptions = hazardPoints.Select(h => h.Area)
                .Concat(inspectionPoints.Select(i => i.Area))
                .Concat(p5mPoints.Select(p => p.Area))
                .Concat(safetyTalkPoints.Select(s => s.Area))
                .Where(area => !string.IsNullOrWhiteSpace(area))
                .Select(area => area!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(area => area)
                .ToList();

            var selectedGeoArea = !string.IsNullOrWhiteSpace(requestedGeoArea) &&
                                  geoAreaOptions.Any(area => string.Equals(area, requestedGeoArea, StringComparison.OrdinalIgnoreCase))
                ? geoAreaOptions.First(area => string.Equals(area, requestedGeoArea, StringComparison.OrdinalIgnoreCase))
                : geoAreaOptions.FirstOrDefault();

            return new GeoSafetyRadarViewModel
            {
                HazardPoints = hazardPoints,
                InspectionPoints = inspectionPoints,
                P5mPoints = p5mPoints,
                SafetyTalkPoints = safetyTalkPoints,
                GeoAreaOptions = geoAreaOptions,
                SelectedGeoArea = selectedGeoArea
            };
        }

        [HttpGet]
        public async Task<IActionResult> GetCompanyAnalyticsData(int? year = null, int? month = null)
        {
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;

            var (scopeCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var cache = HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"CompanyAnalytics_v6_{scopeCompanyId}_{selectedYear}_{selectedMonth}";

            bool forceRefresh = HttpContext.Request.Query.ContainsKey("refresh") &&
                                string.Equals(HttpContext.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);

            if (!forceRefresh && cache.TryGetValue(cacheKey, out object? cachedResult) && cachedResult != null)
            {
                return Json(cachedResult);
            }

            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);
            var startOfYear = new DateTime(selectedYear, 1, 1);
            var endOfYear = new DateTime(selectedYear, 12, 31, 23, 59, 59);
            var trendStart = startOfMonth.AddMonths(-5);
            var baseStartDate = trendStart < startOfYear ? trendStart : startOfYear;

            int elapsedWeeksYtd = Math.Max(1, ((today < endOfMonth ? today : endOfMonth) - startOfYear.Date).Days / 7 + 1);

            // Companies
            var allCompanies = await _context.Perusahaans.AsNoTracking()
                .Where(p => p.StatusAktif && !ExcludedCompanies.Ids.Contains(p.PerusahaanId))
                .ToListAsync();

            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();

            // Active Karyawans (excluding those joined after selected period)
            var allKaryawans = await _context.Karyawans.AsNoTracking()
                .Where(k => k.StatusAktif && !ExcludedCompanies.Ids.Contains(k.IdPerusahaan) && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonth))
                .ToListAsync();

            var activeKaryawanIds = allKaryawans.Select(k => k.IdKaryawan).ToList();
            var targetMappings = await _context.KaryawanJabatanMappings.AsNoTracking()
                .Where(m => activeKaryawanIds.Contains(m.KaryawanId))
                .ToListAsync();
            var mappingsDict = targetMappings.ToDictionary(m => m.KaryawanId);

            var activeNiks = allKaryawans.Select(k => (k.NoNik ?? string.Empty).Trim()).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
            var activeRosters = await _context.Rosters.AsNoTracking()
                .Where(r => activeNiks.Contains(r.Nik))
                .ToListAsync();
            var rostersByNik = activeRosters
                .GroupBy(r => r.Nik.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var indeximRosterSummaries = await _indeximRosterService.GetIndeximRosterSummariesAsync(selectedYear, selectedMonth);

            int totalDaysInMonth = DateTime.DaysInMonth(selectedYear, selectedMonth);

            int ScaleTarget(int baseTarget, double rat, int daysOnsite)
            {
                if (baseTarget == 0) return 0;
                if (daysOnsite == 0) return 0;
                int scaled = (int)Math.Round(baseTarget * Math.Min(1.0, rat), MidpointRounding.AwayFromZero);
                return Math.Min(baseTarget, Math.Max(scaled, 1));
            }

            var employeeTargets = new Dictionary<string, (int hTar, int insTar, int stTar, int obsTar, int cTar, int p5mTar, int totalMtd, int totalYtd, int wH, int wI, int wST, int wO, int wC)>(StringComparer.OrdinalIgnoreCase);

            foreach (var emp in allKaryawans)
            {
                var nik = (emp.NoNik ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(nik)) continue;

                int hTar = 2, insTar = 1, stTar = 1, obsTar = 0, cTar = 0, p5mTar = 1;
                if (mappingsDict.TryGetValue(emp.IdKaryawan, out var m))
                {
                    hTar = m.TargetHazardReport ?? 2;
                    insTar = m.TargetInspeksi ?? 1;
                    stTar = m.TargetSafetyTalk ?? 1;
                    obsTar = m.TargetObservasi ?? 0;
                    cTar = m.TargetCoaching ?? 0;
                }

                DateTime effectiveEmpStart = (emp.TanggalMasuk.HasValue && emp.TanggalMasuk.Value > startOfMonth)
                    ? emp.TanggalMasuk.Value
                    : startOfMonth;

                var relevantRosters = (rostersByNik.TryGetValue(nik, out var empRosters) && empRosters != null)
                    ? empRosters.Where(r => r.AwalDinas.Date <= endOfMonth.Date && (r.AkhirCuti.Date >= startOfMonth.Date || r.AkhirDinas.Date >= startOfMonth.Date)).ToList()
                    : null;

                var (onsiteDays, hasRoster, _) = ComputeEmployeeOnsiteDays(
                    emp.IdPerusahaan,
                    nik,
                    effectiveEmpStart,
                    startOfMonth,
                    endOfMonth,
                    totalDaysInMonth,
                    relevantRosters,
                    indeximRosterSummaries);

                double ratio = hasRoster ? Math.Min(1.0, (double)onsiteDays / totalDaysInMonth) : 1.0;
                int mH = hasRoster ? ScaleTarget(hTar, ratio, onsiteDays) : hTar;
                int mI = hasRoster ? ScaleTarget(insTar, ratio, onsiteDays) : insTar;
                int mST = hasRoster ? ScaleTarget(stTar, ratio, onsiteDays) : stTar;
                int mO = hasRoster ? ScaleTarget(obsTar, ratio, onsiteDays) : obsTar;
                int mC = hasRoster ? ScaleTarget(cTar, ratio, onsiteDays) : cTar;

                int wH = hTar > 0 ? Math.Max(1, (int)Math.Round(hTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wI = insTar > 0 ? Math.Max(1, (int)Math.Round(insTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wST = stTar > 0 ? Math.Max(1, (int)Math.Round(stTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wO = obsTar > 0 ? Math.Max(1, (int)Math.Round(obsTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wC = cTar > 0 ? Math.Max(1, (int)Math.Round(cTar / 4.0, MidpointRounding.AwayFromZero)) : 0;

                int totalMtd = mH + mI + mST + mO + mC;
                int totalYtd = (wH + wI + wST + wO + wC) * elapsedWeeksYtd;

                employeeTargets[nik] = (mH, mI, mST, mO, mC, p5mTar, totalMtd, totalYtd, wH, wI, wST, wO, wC);
            }

            // Fetch submissions from baseStartDate
            var dbHazards = await _context.HazardReports.AsNoTracking()
                .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && h.Tanggal >= baseStartDate && h.Tanggal <= endOfYear && !ExcludedCompanies.Ids.Contains(h.PerusahaanId!.Value))
                .Select(h => new { CompId = h.PerusahaanId!.Value, Nik = h.Nik.Trim(), Date = h.Tanggal, Time = h.Waktu, KategoriBahaya = h.KategoriBahaya, JenisKetidaksesuaian = h.JenisKetidaksesuaian, Temuan = h.Temuan, JenisBahaya = h.JenisBahaya, TingkatResiko = h.TingkatResiko, Area = h.Area })
                .Distinct()
                .ToListAsync();

            bool IsTtaCategory(string? cat) => cat != null && (cat.Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || cat.Contains("Act", StringComparison.OrdinalIgnoreCase) || cat.Contains("TTA", StringComparison.OrdinalIgnoreCase));
            bool IsKtaCategory(string? cat) => cat != null && (cat.Contains("Kondisi", StringComparison.OrdinalIgnoreCase) || cat.Contains("Condition", StringComparison.OrdinalIgnoreCase) || cat.Contains("KTA", StringComparison.OrdinalIgnoreCase) || cat.Contains("KTC", StringComparison.OrdinalIgnoreCase));

            var dbInspections = await _context.Inspections.AsNoTracking()
                .Where(i => !i.IsDeleted && i.PerusahaanId.HasValue && i.Tanggal >= baseStartDate && i.Tanggal <= endOfYear && !ExcludedCompanies.Ids.Contains(i.PerusahaanId!.Value))
                .Select(i => new { CompId = i.PerusahaanId!.Value, Nik = i.Nik.Trim(), Date = i.Tanggal, Time = i.Waktu })
                .Distinct()
                .Select(i => new { i.CompId, i.Nik, i.Date })
                .ToListAsync();

            var rawSafetyTalks = await _context.SafetyTalks.AsNoTracking()
                .Where(s => !s.IsDeleted && s.PerusahaanId.HasValue && s.Tanggal >= baseStartDate && s.Tanggal <= endOfYear && !ExcludedCompanies.Ids.Contains(s.PerusahaanId!.Value))
                .Select(s => new { CompId = s.PerusahaanId!.Value, Nik = s.Nik.Trim(), Date = s.Tanggal })
                .ToListAsync();

            var dbSafetyTalks = rawSafetyTalks
                .Select(s => new { s.CompId, s.Nik, s.Date })
                .ToList();

            var rawP5ms = await _context.P5ms.AsNoTracking()
                .Where(p => !p.IsDeleted && p.PerusahaanId.HasValue && p.Tanggal >= baseStartDate && p.Tanggal <= endOfYear && !ExcludedCompanies.Ids.Contains(p.PerusahaanId!.Value))
                .Select(p => new { CompId = p.PerusahaanId!.Value, Nik = p.Nik.Trim(), Date = p.Tanggal, Time = p.Waktu })
                .Distinct()
                .ToListAsync();

            var dbP5ms = rawP5ms
                .Select(p => new { p.CompId, p.Nik, p.Date })
                .ToList();

            var dbCoachings = await _context.Coachings.AsNoTracking()
                .Where(c => !c.IsDeleted && c.PerusahaanId.HasValue && c.CreatedAt >= baseStartDate && c.CreatedAt <= endOfYear && !ExcludedCompanies.Ids.Contains(c.PerusahaanId!.Value))
                .Select(c => new { CompId = c.PerusahaanId!.Value, Nik = c.Nik.Trim(), Date = c.CreatedAt, Time = c.Waktu, Tema = c.Tema })
                .Distinct()
                .Select(c => new { c.CompId, c.Nik, c.Date })
                .ToListAsync();

            var dbObservations = await (from o in _context.Observations.AsNoTracking()
                                        join k in _context.Karyawans.AsNoTracking() on o.Nik equals k.NoNik
                                        where !o.IsDeleted && o.CreatedAt >= baseStartDate && o.CreatedAt <= endOfYear && !ExcludedCompanies.Ids.Contains(k.IdPerusahaan)
                                        select new { CompId = k.IdPerusahaan, Nik = o.Nik.Trim(), Date = o.CreatedAt, ObsDate = o.Date, Activity = o.KegiatanYangDiamati })
                                       .Distinct()
                                       .Select(o => new { o.CompId, o.Nik, o.Date })
                                       .ToListAsync();

            // Determine Company Tier
            var parentCompanyIds = new HashSet<int>(allCompanies.Where(c => c.PerusahaanIndukId.HasValue && c.PerusahaanIndukId.Value > 0).Select(c => c.PerusahaanIndukId!.Value));
            foreach (var r in relations.Where(r => r.ParentCompanyId.HasValue && r.ParentCompanyId.Value > 0))
            {
                parentCompanyIds.Add(r.ParentCompanyId!.Value);
            }

            string DetermineTier(PerusahaanView c)
            {
                var name = (c.NamaPerusahaan ?? string.Empty).ToUpperInvariant();
                if (name.Contains("INDEXIM")) return "Owner";
                if (parentCompanyIds.Contains(c.PerusahaanId) || name.Contains("KALIMANTAN PRIMA PERSADA") || name.Contains("UNGGUL DINAMIKA") || name.Contains("MEGA GLOBAL") || name.Contains("GANESA"))
                {
                    return "Maincon";
                }
                return "Subcon";
            }

            var companyStatsList = new List<object>();

            int grandMtdTarget = 0, grandMtdActual = 0;
            int grandYtdTarget = 0, grandYtdActual = 0;

            int saMtdHazTarget = 0, saMtdHazActual = 0;
            int saMtdInsTarget = 0, saMtdInsActual = 0;
            int saMtdStTarget = 0, saMtdStActual = 0;
            int saMtdObsTarget = 0, saMtdObsActual = 0;
            int saMtdCoaTarget = 0, saMtdCoaActual = 0;
            int saMtdP5mTarget = 0, saMtdP5mActual = 0;

            int saYtdHazTarget = 0, saYtdHazActual = 0;
            int saYtdInsTarget = 0, saYtdInsActual = 0;
            int saYtdStTarget = 0, saYtdStActual = 0;
            int saYtdObsTarget = 0, saYtdObsActual = 0;
            int saYtdCoaTarget = 0, saYtdCoaActual = 0;
            int saYtdP5mTarget = 0, saYtdP5mActual = 0;

            foreach (var comp in allCompanies)
            {
                if (scopeCompanyId.HasValue && !allowedCompanyIds.Contains(comp.PerusahaanId))
                {
                    continue;
                }

                var compEmployees = allKaryawans.Where(k => k.IdPerusahaan == comp.PerusahaanId).ToList();
                int empCount = compEmployees.Count;
                if (empCount == 0) continue;

                // Submissions for this company
                var cHaz = dbHazards.Where(x => x.CompId == comp.PerusahaanId).ToList();
                var cIns = dbInspections.Where(x => x.CompId == comp.PerusahaanId).ToList();
                var cST = dbSafetyTalks.Where(x => x.CompId == comp.PerusahaanId).ToList();
                var cP5m = dbP5ms.Where(x => x.CompId == comp.PerusahaanId).ToList();
                var cCoa = dbCoachings.Where(x => x.CompId == comp.PerusahaanId).ToList();
                var cObs = dbObservations.Where(x => x.CompId == comp.PerusahaanId).ToList();

                var hazMtdNik = cHaz.Where(x => x.Date >= startOfMonth && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var insMtdNik = cIns.Where(x => x.Date >= startOfMonth && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var stMtdNik = cST.Where(x => x.Date >= startOfMonth && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var p5mMtdNik = cP5m.Where(x => x.Date >= startOfMonth && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var coaMtdNik = cCoa.Where(x => x.Date >= startOfMonth && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var obsMtdNik = cObs.Where(x => x.Date >= startOfMonth && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                var hazYtdNik = cHaz.Where(x => x.Date >= startOfYear && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var insYtdNik = cIns.Where(x => x.Date >= startOfYear && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var stYtdNik = cST.Where(x => x.Date >= startOfYear && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var p5mYtdNik = cP5m.Where(x => x.Date >= startOfYear && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var coaYtdNik = cCoa.Where(x => x.Date >= startOfYear && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var obsYtdNik = cObs.Where(x => x.Date >= startOfYear && x.Date <= endOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                int compMtdTarget = 0, compMtdActual = 0;
                int compYtdTarget = 0, compYtdActual = 0;

                int compMtdHaz = 0, compMtdIns = 0, compMtdST = 0, compMtdObs = 0, compMtdCoa = 0, compMtdP5m = 0;
                int compYtdHaz = 0, compYtdIns = 0, compYtdST = 0, compYtdObs = 0, compYtdCoa = 0, compYtdP5m = 0;

                int compMtdHazTgt = 0, compMtdInsTgt = 0, compMtdStTgt = 0, compMtdObsTgt = 0, compMtdCoaTgt = 0, compMtdP5mTgt = 0;
                int compYtdHazTgt = 0, compYtdInsTgt = 0, compYtdStTgt = 0, compYtdObsTgt = 0, compYtdCoaTgt = 0, compYtdP5mTgt = 0;

                foreach (var emp in compEmployees)
                {
                    var nik = (emp.NoNik ?? string.Empty).Trim();
                    int hTar = 2, insTar = 1, stTar = 1, obsTar = 0, cTar = 0, p5mTar = 1;
                    int wH = 1, wI = 1, wST = 1, wO = 0, wC = 0;
                    int empTotalMtd = 4, empTotalYtd = 4 * elapsedWeeksYtd;

                    if (employeeTargets.TryGetValue(nik, out var et))
                    {
                        hTar = et.hTar; insTar = et.insTar; stTar = et.stTar; obsTar = et.obsTar; cTar = et.cTar; p5mTar = et.p5mTar;
                        wH = et.wH; wI = et.wI; wST = et.wST; wO = et.wO; wC = et.wC;
                        empTotalMtd = et.totalMtd; empTotalYtd = et.totalYtd;
                    }

                    int yH = wH * elapsedWeeksYtd;
                    int yI = wI * elapsedWeeksYtd;
                    int yST = wST * elapsedWeeksYtd;
                    int yO = wO * elapsedWeeksYtd;
                    int yC = wC * elapsedWeeksYtd;
                    int yP5 = p5mTar * elapsedWeeksYtd;

                    compMtdTarget += empTotalMtd;
                    compYtdTarget += empTotalYtd;

                    compMtdHazTgt += hTar; compMtdInsTgt += insTar; compMtdStTgt += stTar; compMtdObsTgt += obsTar; compMtdCoaTgt += cTar; compMtdP5mTgt += p5mTar;
                    compYtdHazTgt += yH; compYtdInsTgt += yI; compYtdStTgt += yST; compYtdObsTgt += yO; compYtdCoaTgt += yC; compYtdP5mTgt += yP5;

                    int aHazM = hazMtdNik.TryGetValue(nik, out var hM) ? hM : 0;
                    int aInsM = insMtdNik.TryGetValue(nik, out var iM) ? iM : 0;
                    int aSTM = stMtdNik.TryGetValue(nik, out var stM) ? stM : 0;
                    int aObsM = obsMtdNik.TryGetValue(nik, out var oM) ? oM : 0;
                    int aCoaM = coaMtdNik.TryGetValue(nik, out var cM) ? cM : 0;
                    int aP5M = p5mMtdNik.TryGetValue(nik, out var pM) ? pM : 0;

                    int aHazY = hazYtdNik.TryGetValue(nik, out var hY) ? hY : 0;
                    int aInsY = insYtdNik.TryGetValue(nik, out var iY) ? iY : 0;
                    int aSTY = stYtdNik.TryGetValue(nik, out var stY) ? stY : 0;
                    int aObsY = obsYtdNik.TryGetValue(nik, out var oY) ? oY : 0;
                    int aCoaY = coaYtdNik.TryGetValue(nik, out var cY) ? cY : 0;
                    int aP5Y = p5mYtdNik.TryGetValue(nik, out var pY) ? pY : 0;

                    // MTD Capping
                    compMtdActual += Math.Min(aHazM, hTar) + Math.Min(aInsM, insTar) + Math.Min(aSTM, stTar) + Math.Min(aObsM, obsTar) + Math.Min(aCoaM, cTar);
                    compMtdHaz += Math.Min(aHazM, hTar);
                    compMtdIns += Math.Min(aInsM, insTar);
                    compMtdST += Math.Min(aSTM, stTar);
                    compMtdObs += Math.Min(aObsM, obsTar);
                    compMtdCoa += Math.Min(aCoaM, cTar);
                    compMtdP5m += aP5M;

                    // YTD Capping
                    compYtdActual += Math.Min(aHazY, yH) + Math.Min(aInsY, yI) + Math.Min(aSTY, yST) + Math.Min(aObsY, yO) + Math.Min(aCoaY, yC);
                    compYtdHaz += Math.Min(aHazY, yH);
                    compYtdIns += Math.Min(aInsY, yI);
                    compYtdST += Math.Min(aSTY, yST);
                    compYtdObs += Math.Min(aObsY, yO);
                    compYtdCoa += Math.Min(aCoaY, yC);
                    compYtdP5m += aP5Y;
                }

                double mtdRate = compMtdTarget > 0 ? Math.Min(100.0, Math.Round((double)compMtdActual / compMtdTarget * 100.0, 1)) : 0.0;
                double ytdRate = compYtdTarget > 0 ? Math.Min(100.0, Math.Round((double)compYtdActual / compYtdTarget * 100.0, 1)) : 0.0;

                grandMtdTarget += compMtdTarget;
                grandMtdActual += compMtdActual;
                grandYtdTarget += compYtdTarget;
                grandYtdActual += compYtdActual;

                saMtdHazTarget += compMtdHazTgt; saMtdHazActual += compMtdHaz;
                saMtdInsTarget += compMtdInsTgt; saMtdInsActual += compMtdIns;
                saMtdStTarget += compMtdStTgt; saMtdStActual += compMtdST;
                saMtdObsTarget += compMtdObsTgt; saMtdObsActual += compMtdObs;
                saMtdCoaTarget += compMtdCoaTgt; saMtdCoaActual += compMtdCoa;
                saMtdP5mTarget += compMtdP5mTgt; saMtdP5mActual += compMtdP5m;

                saYtdHazTarget += compYtdHazTgt; saYtdHazActual += compYtdHaz;
                saYtdInsTarget += compYtdInsTgt; saYtdInsActual += compYtdIns;
                saYtdStTarget += compYtdStTgt; saYtdStActual += compYtdST;
                saYtdObsTarget += compYtdObsTgt; saYtdObsActual += compYtdObs;
                saYtdCoaTarget += compYtdCoaTgt; saYtdCoaActual += compYtdCoa;
                saYtdP5mTarget += compYtdP5mTgt; saYtdP5mActual += compYtdP5m;

                int compMtdHazKta = cHaz.Count(x => x.Date >= startOfMonth && x.Date <= endOfMonth && IsKtaCategory(x.KategoriBahaya));
                int compMtdHazTta = cHaz.Count(x => x.Date >= startOfMonth && x.Date <= endOfMonth && IsTtaCategory(x.KategoriBahaya));
                int compYtdHazKta = cHaz.Count(x => x.Date >= startOfYear && x.Date <= endOfMonth && IsKtaCategory(x.KategoriBahaya));
                int compYtdHazTta = cHaz.Count(x => x.Date >= startOfYear && x.Date <= endOfMonth && IsTtaCategory(x.KategoriBahaya));

                companyStatsList.Add(new
                {
                    CompanyId = comp.PerusahaanId,
                    CompanyName = comp.NamaPerusahaan ?? "Unknown",
                    Tier = DetermineTier(comp),
                    ActiveEmployees = empCount,
                    MtdTarget = compMtdTarget,
                    MtdActual = compMtdActual,
                    MtdRate = mtdRate,
                    YtdTarget = compYtdTarget,
                    YtdActual = compYtdActual,
                    YtdRate = ytdRate,
                    HazardMtd = compMtdHaz,
                    HazardYtd = compYtdHaz,
                    HazardMtdKta = compMtdHazKta,
                    HazardMtdTta = compMtdHazTta,
                    HazardYtdKta = compYtdHazKta,
                    HazardYtdTta = compYtdHazTta,
                    InspeksiMtd = compMtdIns,
                    InspeksiYtd = compYtdIns,
                    SafetyTalkMtd = compMtdST,
                    SafetyTalkYtd = compYtdST,
                    ObservasiMtd = compMtdObs,
                    ObservasiYtd = compYtdObs,
                    CoachingMtd = compMtdCoa,
                    CoachingYtd = compYtdCoa,
                    P5mMtd = compMtdP5m,
                    P5mYtd = compYtdP5m
                });
            }

            // 6-Month Trend (in-memory aggregation)
            var monthlyTrend = new List<object>();
            for (int i = 5; i >= 0; i--)
            {
                var mStart = new DateTime(selectedYear, selectedMonth, 1).AddMonths(-i);
                var mEnd = mStart.AddMonths(1).AddTicks(-1);

                int hCount = dbHazards.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int hKta = dbHazards.Count(x => x.Date >= mStart && x.Date <= mEnd && IsKtaCategory(x.KategoriBahaya));
                int hTta = dbHazards.Count(x => x.Date >= mStart && x.Date <= mEnd && IsTtaCategory(x.KategoriBahaya));
                int iCount = dbInspections.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int sCount = dbSafetyTalks.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int pCount = dbP5ms.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int cCount = dbCoachings.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int oCount = dbObservations.Count(x => x.Date >= mStart && x.Date <= mEnd);

                monthlyTrend.Add(new
                {
                    MonthLabel = mStart.ToString("MMM yyyy"),
                    Hazards = hCount,
                    HazardsKta = hKta,
                    HazardsTta = hTta,
                    Inspections = iCount,
                    SafetyTalks = sCount,
                    P5ms = pCount,
                    Coachings = cCount,
                    Observations = oCount,
                    Total = hCount + iCount + sCount + pCount + cCount + oCount
                });
            }

            // YTD Monthly Progression & Growth Breakdown (Jan to Dec of selectedYear)
            var ytdMonthlyProgression = new List<object>();
            int runningCumulative = 0;
            int prevMonthTotal = 0;

            int maxMonthToCompute = (selectedYear < today.Year) ? 12 : Math.Max(selectedMonth, today.Month);
            for (int m = 1; m <= maxMonthToCompute; m++)
            {
                var mStart = new DateTime(selectedYear, m, 1);
                var mEnd = mStart.AddMonths(1).AddTicks(-1);

                int hCount = dbHazards.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int hKta = dbHazards.Count(x => x.Date >= mStart && x.Date <= mEnd && IsKtaCategory(x.KategoriBahaya));
                int hTta = dbHazards.Count(x => x.Date >= mStart && x.Date <= mEnd && IsTtaCategory(x.KategoriBahaya));
                int iCount = dbInspections.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int sCount = dbSafetyTalks.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int pCount = dbP5ms.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int cCount = dbCoachings.Count(x => x.Date >= mStart && x.Date <= mEnd);
                int oCount = dbObservations.Count(x => x.Date >= mStart && x.Date <= mEnd);

                int monthTotal = hCount + iCount + sCount + pCount + cCount + oCount;
                runningCumulative += monthTotal;

                double growthRate = 0;
                if (prevMonthTotal > 0)
                {
                    growthRate = Math.Round(((double)(monthTotal - prevMonthTotal) / prevMonthTotal) * 100.0, 1);
                }

                prevMonthTotal = monthTotal;

                ytdMonthlyProgression.Add(new
                {
                    Month = m,
                    MonthName = mStart.ToString("MMMM", new System.Globalization.CultureInfo("id-ID")),
                    MonthShort = mStart.ToString("MMM", new System.Globalization.CultureInfo("id-ID")),
                    MonthYear = mStart.ToString("MMM yyyy", new System.Globalization.CultureInfo("id-ID")),
                    Hazards = hCount,
                    HazardsKta = hKta,
                    HazardsTta = hTta,
                    Inspections = iCount,
                    SafetyTalks = sCount,
                    P5ms = pCount,
                    Coachings = cCount,
                    Observations = oCount,
                    Total = monthTotal,
                    Cumulative = runningCumulative,
                    GrowthRate = growthRate
                });
            }

            double avgMtdRate = grandMtdTarget > 0 ? Math.Min(100.0, Math.Round((double)grandMtdActual / grandMtdTarget * 100.0, 1)) : 0.0;
            double avgYtdRate = grandYtdTarget > 0 ? Math.Min(100.0, Math.Round((double)grandYtdActual / grandYtdTarget * 100.0, 1)) : 0.0;

            // Overall Hazard KTA vs TTA Analysis for MTD & YTD
            var mtdHazards = dbHazards.Where(x => x.Date >= startOfMonth && x.Date <= endOfMonth).ToList();
            int mtdHazTotal = mtdHazards.Count;
            int mtdHazKta = mtdHazards.Count(x => IsKtaCategory(x.KategoriBahaya));
            int mtdHazTta = mtdHazards.Count(x => IsTtaCategory(x.KategoriBahaya));
            double mtdHazKtaPct = mtdHazTotal > 0 ? Math.Round((double)mtdHazKta / mtdHazTotal * 100.0, 1) : 0.0;
            double mtdHazTtaPct = mtdHazTotal > 0 ? Math.Round((double)mtdHazTta / mtdHazTotal * 100.0, 1) : 0.0;

            var ytdHazards = dbHazards.Where(x => x.Date >= startOfYear && x.Date <= endOfMonth).ToList();
            int ytdHazTotal = ytdHazards.Count;
            int ytdHazKta = ytdHazards.Count(x => IsKtaCategory(x.KategoriBahaya));
            int ytdHazTta = ytdHazards.Count(x => IsTtaCategory(x.KategoriBahaya));
            double ytdHazKtaPct = ytdHazTotal > 0 ? Math.Round((double)ytdHazKta / ytdHazTotal * 100.0, 1) : 0.0;
            double ytdHazTtaPct = ytdHazTotal > 0 ? Math.Round((double)ytdHazTta / ytdHazTotal * 100.0, 1) : 0.0;

            var hazardBreakdown = new
            {
                mtd = new
                {
                    total = mtdHazTotal,
                    kta = mtdHazKta,
                    tta = mtdHazTta,
                    ktaPct = mtdHazKtaPct,
                    ttaPct = mtdHazTtaPct
                },
                ytd = new
                {
                    total = ytdHazTotal,
                    kta = ytdHazKta,
                    tta = ytdHazTta,
                    ktaPct = ytdHazKtaPct,
                    ttaPct = ytdHazTtaPct
                }
            };

            // 3-Month Categorized Hazard Trend (Unsafe Action vs Unsafe Condition)
            // Aturan Bisnis: Jika periode aktif saat ini dan tanggal <= 15, periode 3 bulan adalah 3 bulan sebelumnya (cth: Jun, Jul, Aug).
            // Setelah tanggal 15 (hari > 15), periode bergeser ke (Jul, Aug, Sep).
            DateTime m3TargetMonth;
            if (selectedYear == today.Year && selectedMonth == today.Month)
            {
                m3TargetMonth = today.Day <= 15 ? startOfMonth.AddMonths(-1) : startOfMonth;
            }
            else
            {
                m3TargetMonth = startOfMonth;
            }

            DateTime m3Start = new DateTime(m3TargetMonth.Year, m3TargetMonth.Month, 1);
            DateTime m3End = m3Start.AddMonths(1).AddTicks(-1);
            DateTime m2Start = m3Start.AddMonths(-1);
            DateTime m2End = m3Start.AddTicks(-1);
            DateTime m1Start = m2Start.AddMonths(-1);
            DateTime m1End = m2Start.AddTicks(-1);

            string m1Label = m1Start.ToString("MMM", new System.Globalization.CultureInfo("en-US"));
            string m2Label = m2Start.ToString("MMM", new System.Globalization.CultureInfo("en-US"));
            string m3Label = m3Start.ToString("MMM", new System.Globalization.CultureInfo("en-US"));

            string ClassifyTta(string? jk, string? tm, string? jb)
            {
                string text = $"{jk} {tm} {jb}".ToUpper();
                if (text.Contains("APD") || text.Contains("HELM") || text.Contains("SARUNG TANGAN") || text.Contains("KACAMATA") || text.Contains("SAFETY SHOES") || text.Contains("FACESHIELD") || text.Contains("MASKER") || text.Contains("PELINDUNG"))
                    return "APD";
                if (text.Contains("PROSEDUR") || text.Contains("SOP") || text.Contains("WI") || text.Contains("IK") || text.Contains("INSTRUKSI") || text.Contains("MELANGGAR") || text.Contains("DUMPING") || text.Contains("LOTO"))
                    return "Penyimpangan SOP";
                if (text.Contains("HOUSE KEEPING") || text.Contains("HOUSEKEEPING") || text.Contains("5R") || text.Contains("KEBERSIHAN") || text.Contains("SAMPAH") || text.Contains("KERAPIHAN") || text.Contains("MESS") || text.Contains("TOILET"))
                    return "Housekeeping / Kebersihan Pribadi";
                if (text.Contains("AREA KERJA") || text.Contains("KELAYAKAN AREA") || text.Contains("FRONT") || text.Contains("DISPOSAL") || text.Contains("BENCH") || text.Contains("TEBING"))
                    return "Kelayakan / Standard Area Kerja";
                if (text.Contains("POSISI PEKERJA") || text.Contains("POSISI KERJA") || text.Contains("ERGONOMI") || text.Contains("DUDUK") || text.Contains("POSTUR") || text.Contains("ANGKAT"))
                    return "Posisi Kerja / Ergonomi";
                if (text.Contains("JALAN") || text.Contains("UNDULATING") || text.Contains("AMBLAS") || text.Contains("BERLUBANG") || text.Contains("MANUVER") || text.Contains("KECEPATAN") || text.Contains("SPEED") || text.Contains("JARAK IRING"))
                    return "Kondisi Pengoperasian di Jalan";
                if (text.Contains("RAMBU") || text.Contains("TRAFFIC SIGN") || text.Contains("PATOK") || text.Contains("SIGN BOARD") || text.Contains("TRAFFIC"))
                    return "Kepatuhan Rambu & Traffic";
                if (text.Contains("MATERIAL TERKONTAMINASI") || text.Contains("CECERAN") || text.Contains("LIMBAH") || text.Contains("B3") || text.Contains("TUMPAHAN") || text.Contains("OLI"))
                    return "Material Terkontaminasi / B3";
                if (text.Contains("SALAH PENEMPATAN") || text.Contains("PENYIMPANAN") || text.Contains("TOOLS") || text.Contains("PERKAKAS") || text.Contains("GANJAL"))
                    return "Salah Penempatan Tools & Peralatan";
                if (text.Contains("MOTIVASI") || text.Contains("DISIPLIN") || text.Contains("TIDUR") || text.Contains("CLOSE EYES") || text.Contains("FATIGUE") || text.Contains("HP") || text.Contains("HANDPHONE") || text.Contains("DISTRAKSI"))
                    return "Disiplin Kerja / Fatigue / Distraksi";
                if (text.Contains("ALAT KESELAMATAN") || text.Contains("APAR") || text.Contains("SAFETY DEVICE") || text.Contains("WHEEL CHOCK") || text.Contains("SEATBELT"))
                    return "Penggunaan Alat Keselamatan";
                return "Kategori lain-lain (Umum)";
            }

            string ClassifyKta(string? jk, string? tm, string? jb)
            {
                string text = $"{jk} {tm} {jb}".ToUpper();
                if (text.Contains("JALAN") || text.Contains("UNDULATING") || text.Contains("AMBLAS") || text.Contains("BERLUBANG") || text.Contains("LICIN") || text.Contains("GRADE") || text.Contains("SEMPIT") || text.Contains("TANGGUL") || text.Contains("DRAINASE") || text.Contains("PARIT"))
                    return "Kondisi Jalan";
                if (text.Contains("HOUSE KEEPING") || text.Contains("HOUSEKEEPING") || text.Contains("5R") || text.Contains("KEBERSIHAN") || text.Contains("SAMPAH") || text.Contains("KERAPIHAN") || text.Contains("TOILET"))
                    return "Housekeeping & 5R";
                if (text.Contains("DEBU") || text.Contains("KABUT") || text.Contains("ASAP") || text.Contains("JARAK PANDANG") || text.Contains("PANDANGAN"))
                    return "Debu & Jarak Pandang";
                if (text.Contains("RAMBU") || text.Contains("TRAFFIC") || text.Contains("PATOK") || text.Contains("SIGN BOARD") || text.Contains("REFLEKTOR"))
                    return "Rambu & Traffic";
                if (text.Contains("UNIT") || text.Contains("P2H") || text.Contains("VEHICLE") || text.Contains("ALAT") || text.Contains("HOSE") || text.Contains("REM") || text.Contains("BAN") || text.Contains("LAMPU") || text.Contains("CRACK") || text.Contains("LEAK") || text.Contains("RUSAK") || text.Contains("MAINTENANCE") || text.Contains("PERAWATAN") || text.Contains("MEKANIKAL"))
                    return "Kondisi Unit & P2H";
                if (text.Contains("FRONT") || text.Contains("DISPOSAL") || text.Contains("BENCH") || text.Contains("TEBING") || text.Contains("LONGSOR") || text.Contains("AREA KERJA") || text.Contains("KELAYAKAN AREA") || text.Contains("SLOPE"))
                    return "Kelayakan Area Kerja (Front/Disposal)";
                if (text.Contains("MATERIAL TERKONTAMINASI") || text.Contains("CECERAN") || text.Contains("LIMBAH") || text.Contains("B3") || text.Contains("TUMPAHAN") || text.Contains("OLI"))
                    return "Ceceran B3 & Lingkungan";
                if (text.Contains("BATU BARA") || text.Contains("BATUBARA") || text.Contains("SPONTANEOUS") || text.Contains("TERBAKAR") || text.Contains("ASAP BATUBARA"))
                    return "Batubara Terbakar";
                if (text.Contains("LISTRIK") || text.Contains("ELECTRICAL") || text.Contains("KABEL") || text.Contains("PANEL") || text.Contains("GENSET"))
                    return "Kelistrikan / Instalasi Elektrikal";
                if (text.Contains("OBJEK TIDAK AMAN") || text.Contains("BENDA JATUH") || text.Contains("POTENSI BAHAYA"))
                    return "Objek / Benda Tidak Aman";
                return "Kategori lain-lain (Umum)";
            }

            var ttaUserOrder = new[] { "APD", "Penyimpangan SOP", "Housekeeping / Kebersihan Pribadi", "Kategori lain-lain (Umum)", "Kelayakan / Standard Area Kerja", "Posisi Kerja / Ergonomi", "Kondisi Pengoperasian di Jalan", "Kepatuhan Rambu & Traffic", "Material Terkontaminasi / B3", "Salah Penempatan Tools & Peralatan", "Disiplin Kerja / Fatigue / Distraksi", "Penggunaan Alat Keselamatan" };
            var ktaUserOrder = new[] { "Kondisi Jalan", "Housekeeping & 5R", "Debu & Jarak Pandang", "Rambu & Traffic", "Kondisi Unit & P2H", "Kelayakan Area Kerja (Front/Disposal)", "Kategori lain-lain (Umum)", "Kelistrikan / Instalasi Elektrikal", "Ceceran B3 & Lingkungan", "Objek / Benda Tidak Aman", "Batubara Terbakar" };

            var hazards3M = dbHazards.Where(x => x.Date >= m1Start && x.Date <= m3End).ToList();
            var ttaHazards3M = hazards3M.Where(x => IsTtaCategory(x.KategoriBahaya)).ToList();
            var ktaHazards3M = hazards3M.Where(x => IsKtaCategory(x.KategoriBahaya)).ToList();

            int totalTta3M = ttaHazards3M.Count;
            int totalKta3M = ktaHazards3M.Count;

            var ttaCategoryList = new List<object>();
            foreach (var catName in ttaUserOrder)
            {
                int c1 = ttaHazards3M.Count(x => x.Date >= m1Start && x.Date <= m1End && ClassifyTta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                int c2 = ttaHazards3M.Count(x => x.Date >= m2Start && x.Date <= m2End && ClassifyTta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                int c3 = ttaHazards3M.Count(x => x.Date >= m3Start && x.Date <= m3End && ClassifyTta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                int tot = c1 + c2 + c3;
                double pct = totalTta3M > 0 ? Math.Round((double)tot / totalTta3M * 100.0, 1) : 0.0;
                int d1 = c2 - c1;
                int d2 = c3 - c2;
                string trend = d2 > 0 ? "up" : (d2 < 0 ? "down" : "same");

                ttaCategoryList.Add(new
                {
                    name = catName,
                    m1 = c1,
                    m2 = c2,
                    m3 = c3,
                    total = tot,
                    pct,
                    delta1 = d1,
                    delta2 = d2,
                    trend,
                    isUp = d2 > 0
                });
            }

            var ktaCategoryList = new List<object>();
            foreach (var catName in ktaUserOrder)
            {
                int c1 = ktaHazards3M.Count(x => x.Date >= m1Start && x.Date <= m1End && ClassifyKta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                int c2 = ktaHazards3M.Count(x => x.Date >= m2Start && x.Date <= m2End && ClassifyKta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                int c3 = ktaHazards3M.Count(x => x.Date >= m3Start && x.Date <= m3End && ClassifyKta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                int tot = c1 + c2 + c3;
                double pct = totalKta3M > 0 ? Math.Round((double)tot / totalKta3M * 100.0, 1) : 0.0;
                int d1 = c2 - c1;
                int d2 = c3 - c2;
                string trend = d2 > 0 ? "up" : (d2 < 0 ? "down" : "same");

                ktaCategoryList.Add(new
                {
                    name = catName,
                    m1 = c1,
                    m2 = c2,
                    m3 = c3,
                    total = tot,
                    pct,
                    delta1 = d1,
                    delta2 = d2,
                    trend,
                    isUp = d2 > 0
                });
            }

            // YTD Hazard breakdown by category
            var ttaHazardsYtd = ytdHazards.Where(x => IsTtaCategory(x.KategoriBahaya)).ToList();
            var ktaHazardsYtd = ytdHazards.Where(x => IsKtaCategory(x.KategoriBahaya)).ToList();
            int totalTtaYtd = ttaHazardsYtd.Count;
            int totalKtaYtd = ktaHazardsYtd.Count;

            var ttaYtdCategoryList = new List<object>();
            foreach (var catName in ttaUserOrder)
            {
                int cYtd = ttaHazardsYtd.Count(x => ClassifyTta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                double pctYtd = totalTtaYtd > 0 ? Math.Round((double)cYtd / totalTtaYtd * 100.0, 1) : 0.0;
                ttaYtdCategoryList.Add(new
                {
                    name = catName,
                    total = cYtd,
                    pct = pctYtd
                });
            }

            var ktaYtdCategoryList = new List<object>();
            foreach (var catName in ktaUserOrder)
            {
                int cYtd = ktaHazardsYtd.Count(x => ClassifyKta(x.JenisKetidaksesuaian, x.Temuan, x.JenisBahaya) == catName);
                double pctYtd = totalKtaYtd > 0 ? Math.Round((double)cYtd / totalKtaYtd * 100.0, 1) : 0.0;
                ktaYtdCategoryList.Add(new
                {
                    name = catName,
                    total = cYtd,
                    pct = pctYtd
                });
            }

            var hazardCategories3M = new
            {
                monthLabels = new[] { m1Label, m2Label, m3Label },
                tta = ttaCategoryList,
                kta = ktaCategoryList,
                ttaYtd = ttaYtdCategoryList,
                ktaYtd = ktaYtdCategoryList,
                summary = new
                {
                    total3M = hazards3M.Count,
                    totalTta = totalTta3M,
                    totalKta = totalKta3M,
                    ttaPct = hazards3M.Count > 0 ? Math.Round((double)totalTta3M / hazards3M.Count * 100.0, 1) : 0.0,
                    ktaPct = hazards3M.Count > 0 ? Math.Round((double)totalKta3M / hazards3M.Count * 100.0, 1) : 0.0,
                    totalYtd = ytdHazTotal,
                    totalTtaYtd,
                    totalKtaYtd,
                    ttaYtdPct = ytdHazTotal > 0 ? Math.Round((double)totalTtaYtd / ytdHazTotal * 100.0, 1) : 0.0,
                    ktaYtdPct = ytdHazTotal > 0 ? Math.Round((double)totalKtaYtd / ytdHazTotal * 100.0, 1) : 0.0
                }
            };

            var responseData = new
            {
                success = true,
                selectedYear,
                selectedMonth,
                summary = new
                {
                    totalEmployees = allKaryawans.Count(k => scopeCompanyId == null || allowedCompanyIds.Contains(k.IdPerusahaan)),
                    grandMtdTarget,
                    grandMtdActual,
                    avgMtdRate,
                    grandYtdTarget,
                    grandYtdActual,
                    avgYtdRate,
                    totalCompanies = companyStatsList.Count
                },
                hazardBreakdown,
                hazardCategories3M,
                companies = companyStatsList,
                saTypes = new
                {
                    labels = new[] { "Hazard Report", "Inspeksi", "Safety Talk", "Observasi", "Coaching", "P5M" },
                    mtdTargets = new[] { saMtdHazTarget, saMtdInsTarget, saMtdStTarget, saMtdObsTarget, saMtdCoaTarget, saMtdP5mTarget },
                    mtdActuals = new[] { saMtdHazActual, saMtdInsActual, saMtdStActual, saMtdObsActual, saMtdCoaActual, saMtdP5mActual },
                    ytdTargets = new[] { saYtdHazTarget, saYtdInsTarget, saYtdStTarget, saYtdObsTarget, saYtdCoaTarget, saYtdP5mTarget },
                    ytdActuals = new[] { saYtdHazActual, saYtdInsActual, saYtdStActual, saYtdObsActual, saYtdCoaActual, saYtdP5mActual }
                },
                monthlyTrend,
                ytdMonthlyProgression
            };

            cache.Set(cacheKey, responseData, TimeSpan.FromMinutes(5));
            return Json(responseData);
        }

        [HttpGet]
        public async Task<IActionResult> GetEmployeeAnalyticsData(int? companyId = null, string? departmentName = null, int? year = null, int? month = null)
        {
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;

            var (scopeCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            int? filterCompId = companyId ?? scopeCompanyId;

            var cache = HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"EmployeeAnalytics_{filterCompId ?? 0}_{departmentName ?? "All"}_{selectedYear}_{selectedMonth}";

            bool forceRefresh = HttpContext.Request.Query.ContainsKey("refresh") &&
                                string.Equals(HttpContext.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);

            if (!forceRefresh && cache.TryGetValue(cacheKey, out object? cachedResult) && cachedResult != null)
            {
                return Json(cachedResult);
            }

            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);
            var startOfYear = new DateTime(selectedYear, 1, 1);
            int elapsedWeeksYtd = Math.Max(1, ((today < endOfMonth ? today : endOfMonth) - startOfYear.Date).Days / 7 + 1);

            var query = from k in _context.Karyawans.AsNoTracking()
                        join p in _context.Personals.AsNoTracking() on k.IdPersonal equals p.IdPersonal
                        join d in _context.Departemens.AsNoTracking() on k.IdDepartemen equals d.DepartemenId into dg
                        from d in dg.DefaultIfEmpty()
                        join c in _context.Perusahaans.AsNoTracking() on k.IdPerusahaan equals c.PerusahaanId into cg
                        from c in cg.DefaultIfEmpty()
                        where k.StatusAktif == true && !ExcludedCompanies.Ids.Contains(k.IdPerusahaan)
                           && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonth)
                        select new
                        {
                            k.IdKaryawan,
                            k.NoNik,
                            Nama = p.NamaLengkap,
                            k.IdPerusahaan,
                            NamaPerusahaan = c != null ? c.NamaPerusahaan : "Unknown",
                            NamaDepartemen = d != null ? d.NamaDepartemen : "General"
                        };

            if (filterCompId.HasValue && filterCompId.Value > 0)
            {
                query = query.Where(k => k.IdPerusahaan == filterCompId.Value);
            }
            else if (scopeCompanyId.HasValue)
            {
                query = query.Where(k => allowedCompanyIds.Contains(k.IdPerusahaan));
            }

            if (!string.IsNullOrWhiteSpace(departmentName) && !string.Equals(departmentName, "All", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(k => k.NamaDepartemen == departmentName);
            }

            var employees = await query.ToListAsync();
            var empIds = employees.Select(e => e.IdKaryawan).ToList();
            var empNiks = employees.Select(e => (e.NoNik ?? string.Empty).Trim()).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();

            var targetMappings = await _context.KaryawanJabatanMappings.AsNoTracking()
                .Where(m => empIds.Contains(m.KaryawanId))
                .ToListAsync();
            var mappingsDict = targetMappings.ToDictionary(m => m.KaryawanId);

            // Submissions
            var hazards = await _context.HazardReports.AsNoTracking()
                .Where(h => !h.IsDeleted && h.Tanggal >= startOfYear && h.Tanggal <= endOfMonth && empNiks.Contains(h.Nik.Trim()))
                .Select(h => new { Nik = h.Nik.Trim(), Date = h.Tanggal })
                .ToListAsync();

            var inspections = await _context.Inspections.AsNoTracking()
                .Where(i => !i.IsDeleted && i.Tanggal >= startOfYear && i.Tanggal <= endOfMonth && empNiks.Contains(i.Nik.Trim()))
                .Select(i => new { Nik = i.Nik.Trim(), Date = i.Tanggal })
                .ToListAsync();

            var safetyTalks = await _context.SafetyTalks.AsNoTracking()
                .Where(s => !s.IsDeleted && s.Tanggal >= startOfYear && s.Tanggal <= endOfMonth && empNiks.Contains(s.Nik.Trim()))
                .Select(s => new { Nik = s.Nik.Trim(), Date = s.Tanggal })
                .ToListAsync();

            var coachings = await _context.Coachings.AsNoTracking()
                .Where(c => !c.IsDeleted && c.CreatedAt >= startOfYear && c.CreatedAt <= endOfMonth && empNiks.Contains(c.Nik.Trim()))
                .Select(c => new { Nik = c.Nik.Trim(), Date = c.CreatedAt })
                .ToListAsync();

            var observations = await _context.Observations.AsNoTracking()
                .Where(o => !o.IsDeleted && o.CreatedAt >= startOfYear && o.CreatedAt <= endOfMonth && empNiks.Contains(o.Nik.Trim()))
                .Select(o => new { Nik = o.Nik.Trim(), Date = o.CreatedAt })
                .ToListAsync();

            var hazMtdNik = hazards.Where(x => x.Date >= startOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var insMtdNik = inspections.Where(x => x.Date >= startOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var stMtdNik = safetyTalks.Where(x => x.Date >= startOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var coaMtdNik = coachings.Where(x => x.Date >= startOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var obsMtdNik = observations.Where(x => x.Date >= startOfMonth).GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var hazYtdNik = hazards.GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var insYtdNik = inspections.GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var stYtdNik = safetyTalks.GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var coaYtdNik = coachings.GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var obsYtdNik = observations.GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var employeeStats = new List<dynamic>();
            int tier100Count = 0, tier80Count = 0, tier50Count = 0, tierLowCount = 0;

            foreach (var emp in employees)
            {
                var nik = (emp.NoNik ?? string.Empty).Trim();
                int hTar = 2, insTar = 1, stTar = 1, obsTar = 0, cTar = 0;
                if (mappingsDict.TryGetValue(emp.IdKaryawan, out var m))
                {
                    hTar = m.TargetHazardReport ?? 2;
                    insTar = m.TargetInspeksi ?? 1;
                    stTar = m.TargetSafetyTalk ?? 1;
                    obsTar = m.TargetObservasi ?? 0;
                    cTar = m.TargetCoaching ?? 0;
                }

                int wH = hTar > 0 ? Math.Max(1, (int)Math.Round(hTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wI = insTar > 0 ? Math.Max(1, (int)Math.Round(insTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wST = stTar > 0 ? Math.Max(1, (int)Math.Round(stTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wO = obsTar > 0 ? Math.Max(1, (int)Math.Round(obsTar / 4.0, MidpointRounding.AwayFromZero)) : 0;
                int wC = cTar > 0 ? Math.Max(1, (int)Math.Round(cTar / 4.0, MidpointRounding.AwayFromZero)) : 0;

                int yH = wH * elapsedWeeksYtd;
                int yI = wI * elapsedWeeksYtd;
                int yST = wST * elapsedWeeksYtd;
                int yO = wO * elapsedWeeksYtd;
                int yC = wC * elapsedWeeksYtd;

                int mtdTarget = hTar + insTar + stTar + obsTar + cTar;
                int ytdTarget = yH + yI + yST + yO + yC;

                int aHazM = hazMtdNik.TryGetValue(nik, out var hm) ? hm : 0;
                int aInsM = insMtdNik.TryGetValue(nik, out var im) ? im : 0;
                int aSTM = stMtdNik.TryGetValue(nik, out var stm) ? stm : 0;
                int aObsM = obsMtdNik.TryGetValue(nik, out var om) ? om : 0;
                int aCoaM = coaMtdNik.TryGetValue(nik, out var cm) ? cm : 0;

                int aHazY = hazYtdNik.TryGetValue(nik, out var hy) ? hy : 0;
                int aInsY = insYtdNik.TryGetValue(nik, out var iy) ? iy : 0;
                int aSTY = stYtdNik.TryGetValue(nik, out var sty) ? sty : 0;
                int aObsY = obsYtdNik.TryGetValue(nik, out var oy) ? oy : 0;
                int aCoaY = coaYtdNik.TryGetValue(nik, out var cy) ? cy : 0;

                int mtdCapped = Math.Min(aHazM, hTar) + Math.Min(aInsM, insTar) + Math.Min(aSTM, stTar) + Math.Min(aObsM, obsTar) + Math.Min(aCoaM, cTar);
                int mtdRaw = aHazM + aInsM + aSTM + aObsM + aCoaM;
                double mtdRate = mtdTarget > 0 ? Math.Min(100.0, Math.Round((double)mtdCapped / mtdTarget * 100.0, 1)) : 100.0;

                int ytdCapped = Math.Min(aHazY, yH) + Math.Min(aInsY, yI) + Math.Min(aSTY, yST) + Math.Min(aObsY, yO) + Math.Min(aCoaY, yC);
                int ytdRaw = aHazY + aInsY + aSTY + aObsY + aCoaY;
                double ytdRate = ytdTarget > 0 ? Math.Min(100.0, Math.Round((double)ytdCapped / ytdTarget * 100.0, 1)) : 100.0;

                if (mtdRate >= 100.0) tier100Count++;
                else if (mtdRate >= 80.0) tier80Count++;
                else if (mtdRate >= 50.0) tier50Count++;
                else tierLowCount++;

                employeeStats.Add(new
                {
                    Nik = nik,
                    Nama = emp.Nama ?? "Unknown",
                    CompanyId = emp.IdPerusahaan,
                    NamaPerusahaan = emp.NamaPerusahaan,
                    NamaDepartemen = emp.NamaDepartemen,
                    MtdTarget = mtdTarget,
                    MtdActual = mtdCapped,
                    MtdRaw = mtdRaw,
                    MtdRate = mtdRate,
                    YtdTarget = ytdTarget,
                    YtdActual = ytdCapped,
                    YtdRaw = ytdRaw,
                    YtdRate = ytdRate,
                    HazardMtd = aHazM,
                    InspeksiMtd = aInsM,
                    SafetyTalkMtd = aSTM,
                    ObservasiMtd = aObsM,
                    CoachingMtd = aCoaM
                });
            }

            var topPerformersMtd = employeeStats.OrderByDescending(e => e.MtdRate).ThenByDescending(e => e.MtdRaw).Take(10).ToList();
            var topPerformersYtd = employeeStats.OrderByDescending(e => e.YtdRate).ThenByDescending(e => e.YtdRaw).Take(10).ToList();
            var lowCompliance = employeeStats.Where(e => (double)e.MtdRate < 50.0).OrderBy(e => e.MtdRate).ThenBy(e => e.MtdRaw).Take(20).ToList();

            var deptSummary = employeeStats.GroupBy(e => (string)e.NamaDepartemen)
                .Select(g => new
                {
                    Department = g.Key,
                    EmployeeCount = g.Count(),
                    AvgMtdRate = Math.Round(g.Average(e => (double)e.MtdRate), 1),
                    AvgYtdRate = Math.Round(g.Average(e => (double)e.YtdRate), 1),
                    TotalMtdSubmissions = g.Sum(e => (int)e.MtdRaw),
                    TotalYtdSubmissions = g.Sum(e => (int)e.YtdRaw)
                })
                .OrderByDescending(d => d.AvgMtdRate)
                .ToList();

            var responseData = new
            {
                success = true,
                selectedYear,
                selectedMonth,
                totalEmployees = employeeStats.Count,
                complianceDistribution = new
                {
                    tier100 = tier100Count,
                    tier80 = tier80Count,
                    tier50 = tier50Count,
                    tierLow = tierLowCount
                },
                topPerformersMtd,
                topPerformersYtd,
                lowCompliance,
                deptSummary
            };

            cache.Set(cacheKey, responseData, TimeSpan.FromMinutes(5));
            return Json(responseData);
        }

        [HttpGet]
        public async Task<IActionResult> GetMonitoringMetricsData(int? year = null, int? month = null)
        {
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;

            var (scopeCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var cache = HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"MonitoringMetrics_{scopeCompanyId}_{selectedYear}_{selectedMonth}";

            bool forceRefresh = HttpContext.Request.Query.ContainsKey("refresh") &&
                                string.Equals(HttpContext.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);

            if (!forceRefresh && cache.TryGetValue(cacheKey, out object? cachedResult) && cachedResult != null)
            {
                return Json(cachedResult);
            }

            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);
            var startOfYear = new DateTime(selectedYear, 1, 1);

            var hazardsBase = _context.HazardReports.AsNoTracking()
                .Where(h => !h.IsDeleted && (scopeCompanyId == null || (h.PerusahaanId.HasValue && allowedCompanyIds.Contains(h.PerusahaanId.Value))));

            var openHazards = await hazardsBase.Where(h => h.StatusTemuan == "Open").Select(h => new { h.TingkatResiko, h.Tanggal, h.Lokasi, h.Area, h.KategoriBahaya }).ToListAsync();
            var monthHazards = await hazardsBase.Where(h => h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth).Select(h => new { h.StatusTemuan, h.TingkatResiko, h.Lokasi, h.KategoriBahaya }).ToListAsync();

            int totalOpen = openHazards.Count;
            int totalClosedMonth = monthHazards.Count(h => h.StatusTemuan == "Closed");
            int totalMonthHazards = monthHazards.Count;

            double complianceClose = totalMonthHazards > 0 ? Math.Round((double)totalClosedMonth / totalMonthHazards * 100.0, 1) : 0.0;

            var overdueDate = DateTime.Now.AddDays(-14);
            int overdueHazards = openHazards.Count(h => h.Tanggal < overdueDate);
            double overdueRate = totalOpen > 0 ? Math.Round((double)overdueHazards / totalOpen * 100.0, 1) : 0.0;

            int openExtreme = openHazards.Count(h => string.Equals(h.TingkatResiko, "Extreme", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "Ekstrim", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "Sangat Berat", StringComparison.OrdinalIgnoreCase));
            int openHigh = openHazards.Count(h => string.Equals(h.TingkatResiko, "High", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "Tinggi", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "Berat", StringComparison.OrdinalIgnoreCase));
            int openMedium = openHazards.Count(h => string.Equals(h.TingkatResiko, "Medium", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "Sedang", StringComparison.OrdinalIgnoreCase));
            int openLow = openHazards.Count(h => string.Equals(h.TingkatResiko, "Low", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "Rendah", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "Ringan", StringComparison.OrdinalIgnoreCase));

            int highRiskOpen = openExtreme + openHigh;
            double complianceRisk = totalOpen > 0 ? Math.Round((double)highRiskOpen / totalOpen * 100.0, 1) : 0.0;

            int GetRiskWeight(string? r)
            {
                if (string.IsNullOrEmpty(r)) return 0;
                if (r.Contains("Extreme", StringComparison.OrdinalIgnoreCase) || r.Contains("Ekstrim", StringComparison.OrdinalIgnoreCase)) return 4;
                if (r.Contains("High", StringComparison.OrdinalIgnoreCase) || r.Contains("Tinggi", StringComparison.OrdinalIgnoreCase)) return 3;
                if (r.Contains("Medium", StringComparison.OrdinalIgnoreCase) || r.Contains("Sedang", StringComparison.OrdinalIgnoreCase)) return 2;
                return 1;
            }

            int totalRiskWeight = monthHazards.Sum(h => GetRiskWeight(h.TingkatResiko));
            int closedRiskWeight = monthHazards.Where(h => h.StatusTemuan == "Closed").Sum(h => GetRiskWeight(h.TingkatResiko));
            double rri = totalRiskWeight > 0 ? Math.Round((double)closedRiskWeight / totalRiskWeight * 100.0, 1) : 0.0;

            var locGroups = monthHazards
                .Where(h => !string.IsNullOrWhiteSpace(h.Lokasi))
                .GroupBy(h => h.Lokasi!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToList();

            int repeatLocations = locGroups.Count(g => g.Count() > 1);
            int totalLocations = locGroups.Count;
            double rhr = totalLocations > 0 ? Math.Round((double)repeatLocations / totalLocations * 100.0, 1) : 0.0;

            var topRepeated = locGroups
                .Where(g => g.Count() > 1)
                .OrderByDescending(g => g.Count())
                .Take(5)
                .Select(g => new { Label = g.Key, Count = g.Count() })
                .ToList();

            // High risk resolution
            int closedHighRisk = monthHazards.Count(h => h.StatusTemuan == "Closed" && (string.Equals(h.TingkatResiko, "Extreme", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "High", StringComparison.OrdinalIgnoreCase)));
            int totalHighRiskMonth = monthHazards.Count(h => string.Equals(h.TingkatResiko, "Extreme", StringComparison.OrdinalIgnoreCase) || string.Equals(h.TingkatResiko, "High", StringComparison.OrdinalIgnoreCase));
            double highRiskResolution = totalHighRiskMonth > 0 ? Math.Round((double)closedHighRisk / totalHighRiskMonth * 100.0, 1) : 0.0;

            // Kategori Bahaya (TTA vs KTA) MTD & YTD
            var kategoriListMtd = monthHazards.Where(h => !string.IsNullOrEmpty(h.KategoriBahaya)).Select(h => h.KategoriBahaya!).ToList();
            int unsafeActCount = kategoriListMtd.Count(k => k.Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || k.Contains("Act", StringComparison.OrdinalIgnoreCase) || k.Contains("TTA", StringComparison.OrdinalIgnoreCase));
            int unsafeConditionCount = kategoriListMtd.Count(k => k.Contains("Kondisi", StringComparison.OrdinalIgnoreCase) || k.Contains("Condition", StringComparison.OrdinalIgnoreCase) || k.Contains("KTA", StringComparison.OrdinalIgnoreCase) || k.Contains("KTC", StringComparison.OrdinalIgnoreCase));

            var ytdHazardsList = await hazardsBase.Where(h => h.Tanggal >= startOfYear && h.Tanggal <= endOfMonth && !string.IsNullOrEmpty(h.KategoriBahaya)).Select(h => h.KategoriBahaya!).ToListAsync();
            int unsafeActCountYtd = ytdHazardsList.Count(k => k.Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || k.Contains("Act", StringComparison.OrdinalIgnoreCase) || k.Contains("TTA", StringComparison.OrdinalIgnoreCase));
            int unsafeConditionCountYtd = ytdHazardsList.Count(k => k.Contains("Kondisi", StringComparison.OrdinalIgnoreCase) || k.Contains("Condition", StringComparison.OrdinalIgnoreCase) || k.Contains("KTA", StringComparison.OrdinalIgnoreCase) || k.Contains("KTC", StringComparison.OrdinalIgnoreCase));

            // Incident pyramid
            var incidents = await _context.IncidentNewsList.AsNoTracking()
                .Where(i => i.IsPublished && (scopeCompanyId == null || (i.PerusahaanId.HasValue && allowedCompanyIds.Contains(i.PerusahaanId.Value))) && (i.TanggalKejadian ?? i.CreatedAt) >= startOfYear)
                .Select(i => new { i.Kategori, i.Judul, i.Konten })
                .ToListAsync();

            int incFatality = incidents.Count(i => (i.Kategori ?? "").Contains("Fatal", StringComparison.OrdinalIgnoreCase));
            int incFirstAid = incidents.Count(i => (i.Kategori ?? "").Contains("First Aid", StringComparison.OrdinalIgnoreCase));
            int incMedical = incidents.Count(i => (i.Kategori ?? "").Contains("Medical", StringComparison.OrdinalIgnoreCase));
            int incProperty = incidents.Count(i => (i.Kategori ?? "").Contains("Property", StringComparison.OrdinalIgnoreCase));
            int incNearMiss = incidents.Count(i => (i.Kategori ?? "").Contains("Near Miss", StringComparison.OrdinalIgnoreCase));
            int incKebakaran = incidents.Count(i => (i.Kategori ?? "").Contains("Kebakaran", StringComparison.OrdinalIgnoreCase) || (i.Kategori ?? "").Contains("Fire", StringComparison.OrdinalIgnoreCase));

            var responseData = new
            {
                success = true,
                gauges = new
                {
                    complianceClose,
                    overdueRate,
                    complianceRisk,
                    rri,
                    rhr,
                    highRiskResolution,
                    totalOpen,
                    repeatLocations,
                    totalLocations
                },
                pyramid = new
                {
                    fatality = incFatality,
                    firstAid = incFirstAid,
                    medicalTreatment = incMedical,
                    propertyDamage = incProperty,
                    nearMiss = incNearMiss,
                    kebakaran = incKebakaran,
                    extreme = openExtreme,
                    high = openHigh,
                    medium = openMedium,
                    low = openLow
                },
                topRepeated,
                kategoriBahaya = new
                {
                    unsafeAct = unsafeActCount,
                    unsafeCondition = unsafeConditionCount,
                    unsafeActMtd = unsafeActCount,
                    unsafeConditionMtd = unsafeConditionCount,
                    unsafeActYtd = unsafeActCountYtd,
                    unsafeConditionYtd = unsafeConditionCountYtd
                },
                hazardBreakdown = new
                {
                    mtd = new
                    {
                        total = unsafeConditionCount + unsafeActCount,
                        kta = unsafeConditionCount,
                        tta = unsafeActCount,
                        ktaPct = (unsafeConditionCount + unsafeActCount) > 0 ? Math.Round((double)unsafeConditionCount / (unsafeConditionCount + unsafeActCount) * 100.0, 1) : 0,
                        ttaPct = (unsafeConditionCount + unsafeActCount) > 0 ? Math.Round((double)unsafeActCount / (unsafeConditionCount + unsafeActCount) * 100.0, 1) : 0
                    },
                    ytd = new
                    {
                        total = unsafeConditionCountYtd + unsafeActCountYtd,
                        kta = unsafeConditionCountYtd,
                        tta = unsafeActCountYtd,
                        ktaPct = (unsafeConditionCountYtd + unsafeActCountYtd) > 0 ? Math.Round((double)unsafeConditionCountYtd / (unsafeConditionCountYtd + unsafeActCountYtd) * 100.0, 1) : 0,
                        ttaPct = (unsafeConditionCountYtd + unsafeActCountYtd) > 0 ? Math.Round((double)unsafeActCountYtd / (unsafeConditionCountYtd + unsafeActCountYtd) * 100.0, 1) : 0
                    }
                }
            };

            cache.Set(cacheKey, responseData, TimeSpan.FromMinutes(5));
            return Json(responseData);
        }

        [HttpGet]
        public async Task<IActionResult> GetHazardTtaKtaEntities(int? year = null, int? month = null, string mode = "mtd")
        {
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;
            bool isMtd = !string.Equals(mode, "ytd", StringComparison.OrdinalIgnoreCase);

            var (scopeCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var cache = HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"HazardTtaKtaEntities_v1_{scopeCompanyId}_{selectedYear}_{selectedMonth}_{mode}";

            bool forceRefresh = HttpContext.Request.Query.ContainsKey("refresh") &&
                                string.Equals(HttpContext.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);

            if (!forceRefresh && cache.TryGetValue(cacheKey, out object? cachedResult) && cachedResult != null)
            {
                return Json(cachedResult);
            }

            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);
            var startOfYear = new DateTime(selectedYear, 1, 1);
            var endOfYear = new DateTime(selectedYear, 12, 31, 23, 59, 59);

            var startDate = isMtd ? startOfMonth : startOfYear;
            var endDate = isMtd ? endOfMonth : (today < endOfYear ? today : endOfYear);

            // Fetch Companies
            var allCompanies = await _context.Perusahaans.AsNoTracking()
                .Where(p => p.StatusAktif && !ExcludedCompanies.Ids.Contains(p.PerusahaanId))
                .ToListAsync();

            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();

            var mainconIds = new HashSet<int> { 1, 3, 4, 5 };

            List<int> GetSubconIds(int parentId)
            {
                var relIds = relations.Where(r => r.ParentCompanyId == parentId && r.ChildCompanyId.HasValue && r.ChildIsActive == true)
                    .Select(r => r.ChildCompanyId!.Value);
                var dirIds = allCompanies.Where(p => p.PerusahaanIndukId == parentId)
                    .Select(p => p.PerusahaanId);
                return relIds.Concat(dirIds).Distinct().Where(id => id != parentId && !mainconIds.Contains(id)).ToList();
            }

            var indeximSubconIds = GetSubconIds(1);
            var uduSubconIds = GetSubconIds(3);
            var kppSubconIds = GetSubconIds(4);
            var mgeSubconIds = GetSubconIds(5);

            // Active Karyawan up to end of selected month
            var allKaryawans = await _context.Karyawans.AsNoTracking()
                .Where(k => k.StatusAktif && !ExcludedCompanies.Ids.Contains(k.IdPerusahaan) && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonth))
                .Select(k => new {
                    k.IdKaryawan,
                    k.IdPerusahaan,
                    k.NoNik,
                    k.TanggalMasuk,
                    k.PerusahaanNodeId
                })
                .ToListAsync();

            var activeKaryawanIds = allKaryawans.Select(k => k.IdKaryawan).ToList();
            var targetMappings = await _context.KaryawanJabatanMappings.AsNoTracking()
                .Where(m => activeKaryawanIds.Contains(m.KaryawanId))
                .ToListAsync();
            var mappingsDict = targetMappings.ToDictionary(m => m.KaryawanId);

            var activeNiks = allKaryawans.Select(k => (k.NoNik ?? string.Empty).Trim())
                .Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();

            var activeRosters = await _context.Rosters.AsNoTracking()
                .Where(r => activeNiks.Contains(r.Nik))
                .ToListAsync();
            var rostersByNik = activeRosters
                .GroupBy(r => r.Nik.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var indeximRosterSummaries = await _indeximRosterService.GetIndeximRosterSummariesAsync(selectedYear, selectedMonth);

            int totalDaysInMonth = DateTime.DaysInMonth(selectedYear, selectedMonth);

            int ScaleTarget(int baseTarget, double rat, int daysOnsite)
            {
                if (baseTarget == 0 || daysOnsite == 0) return 0;
                int scaled = (int)Math.Round(baseTarget * rat, MidpointRounding.AwayFromZero);
                return Math.Max(scaled, 1);
            }

            // Map each employee to their target
            var empTargetDict = new Dictionary<string, (int targetMtd, int targetYtd, int companyId)>(StringComparer.OrdinalIgnoreCase);
            foreach (var emp in allKaryawans)
            {
                var nik = (emp.NoNik ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(nik)) continue;

                int hTar = 2;
                if (mappingsDict.TryGetValue(emp.IdKaryawan, out var m))
                {
                    hTar = m.TargetHazardReport ?? 2;
                }

                DateTime effectiveEmpStart = (emp.TanggalMasuk.HasValue && emp.TanggalMasuk.Value > startOfMonth)
                    ? emp.TanggalMasuk.Value
                    : startOfMonth;
                int possibleDays = Math.Max(1, (endOfMonth - effectiveEmpStart).Days + 1);

                rostersByNik.TryGetValue(nik, out var relevantRosters);
                relevantRosters ??= new List<MBS_SAP.Models.Roster>();

                var (onsiteDays, hasRoster, _) = ComputeEmployeeOnsiteDays(
                    emp.IdPerusahaan,
                    nik,
                    effectiveEmpStart,
                    startOfMonth,
                    endOfMonth,
                    totalDaysInMonth,
                    relevantRosters,
                    indeximRosterSummaries);

                double ratio = (double)onsiteDays / possibleDays;
                int finalMtdTarget = hasRoster ? ScaleTarget(hTar, ratio, onsiteDays) : hTar;

                int monthsElapsed = Math.Max(1, selectedMonth);
                int finalYtdTarget = finalMtdTarget * monthsElapsed;

                empTargetDict[nik] = (finalMtdTarget, finalYtdTarget, emp.IdPerusahaan);
            }

            // Fetch Hazard Reports in period
            var allHazards = await _context.HazardReports.AsNoTracking()
                .Where(h => !h.IsDeleted && h.Tanggal >= startDate && h.Tanggal <= endDate)
                .Select(h => new {
                    h.Nik,
                    h.KategoriBahaya
                })
                .ToListAsync();

            // Group Hazard by NIK
            var hazardsByNik = allHazards
                .Where(h => !string.IsNullOrWhiteSpace(h.Nik))
                .GroupBy(h => h.Nik!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.ToList(),
                    StringComparer.OrdinalIgnoreCase
                );

            var allCompanyIds = allCompanies.Select(p => p.PerusahaanId).ToHashSet();

            object ComputeEntityStats(string id, string groupType, string entityName, string title, List<int> companyIds, string accentColor)
            {
                var validCompIds = companyIds.Where(c => allCompanyIds.Contains(c)).ToHashSet();
                
                var entityEmployees = allKaryawans.Where(k => validCompIds.Contains(k.IdPerusahaan)).ToList();
                var entityNiks = entityEmployees
                    .Select(k => (k.NoNik ?? string.Empty).Trim())
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int totalTarget = 0;
                foreach (var nik in entityNiks)
                {
                    if (empTargetDict.TryGetValue(nik, out var tInfo))
                    {
                        totalTarget += isMtd ? tInfo.targetMtd : tInfo.targetYtd;
                    }
                }

                int totalTta = 0;
                int totalKta = 0;
                int totalRealization = 0;

                foreach (var nik in entityNiks)
                {
                    if (hazardsByNik.TryGetValue(nik, out var hList))
                    {
                        foreach (var h in hList)
                        {
                            totalRealization++;
                            var kat = (h.KategoriBahaya ?? string.Empty).Trim();
                            if (kat.Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || kat.Contains("TTA", StringComparison.OrdinalIgnoreCase))
                            {
                                totalTta++;
                            }
                            else
                            {
                                totalKta++;
                            }
                        }
                    }
                }

                double achievementPct = totalTarget > 0 ? Math.Round(((double)totalRealization / totalTarget) * 100.0, 1) : 0.0;
                double ttaPct = totalRealization > 0 ? Math.Round(((double)totalTta / totalRealization) * 100.0, 1) : 0.0;
                double ktaPct = totalRealization > 0 ? Math.Round(((double)totalKta / totalRealization) * 100.0, 1) : 0.0;

                return new {
                    id = id,
                    groupType = groupType, // "main", "mitra", "total"
                    entityName = entityName, // "INDEXIM", "UDU", "KPP", "MGE"
                    title = title,
                    companyCount = validCompIds.Count,
                    employeeCount = entityNiks.Count,
                    target = totalTarget,
                    realization = totalRealization,
                    achievementPct = achievementPct,
                    ttaCount = totalTta,
                    ttaPct = ttaPct,
                    ktaCount = totalKta,
                    ktaPct = ktaPct,
                    accentColor = accentColor
                };
            }

            var list = new List<object>();

            // Group 1: Perusahaan Utama (Internal)
            list.Add(ComputeEntityStats("indexim_main", "main", "INDEXIM", "INDEXIM (Internal)", new List<int> { 1 }, "#0284c7"));
            list.Add(ComputeEntityStats("udu_main", "main", "UDU", "UDU (Internal)", new List<int> { 3 }, "#10b981"));
            list.Add(ComputeEntityStats("kpp_main", "main", "KPP", "KPP (Internal)", new List<int> { 4 }, "#f59e0b"));
            list.Add(ComputeEntityStats("mge_main", "main", "MGE", "MGE (Internal)", new List<int> { 5 }, "#8b5cf6"));

            // Group 2: Mitra Kerja
            list.Add(ComputeEntityStats("indexim_mitra", "mitra", "INDEXIM", "Mitra INDEXIM", indeximSubconIds, "#06b6d4"));
            list.Add(ComputeEntityStats("udu_mitra", "mitra", "UDU", "Mitra UDU", uduSubconIds, "#14b8a6"));
            list.Add(ComputeEntityStats("kpp_mitra", "mitra", "KPP", "Mitra KPP", kppSubconIds, "#d97706"));
            list.Add(ComputeEntityStats("mge_mitra", "mitra", "MGE", "Mitra MGE", mgeSubconIds, "#a855f7"));

            // Group 3: Total Gabungan
            list.Add(ComputeEntityStats("indexim_total", "total", "INDEXIM", "Total INDEXIM & Mitra", new List<int> { 1 }.Concat(indeximSubconIds).ToList(), "#0369a1"));
            list.Add(ComputeEntityStats("udu_total", "total", "UDU", "Total UDU & Mitra", new List<int> { 3 }.Concat(uduSubconIds).ToList(), "#047857"));
            list.Add(ComputeEntityStats("kpp_total", "total", "KPP", "Total KPP & Mitra", new List<int> { 4 }.Concat(kppSubconIds).ToList(), "#b45309"));
            list.Add(ComputeEntityStats("mge_total", "total", "MGE", "Total MGE & Mitra", new List<int> { 5 }.Concat(mgeSubconIds).ToList(), "#6d28d9"));

            int totalAllHazards = allHazards.Count;
            int totalAllTta = allHazards.Count(h => (h.KategoriBahaya ?? "").Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || (h.KategoriBahaya ?? "").Contains("TTA", StringComparison.OrdinalIgnoreCase));
            int totalAllKta = allHazards.Count(h => !(h.KategoriBahaya ?? "").Contains("Tindakan", StringComparison.OrdinalIgnoreCase) && !(h.KategoriBahaya ?? "").Contains("TTA", StringComparison.OrdinalIgnoreCase));

            var responseData = new {
                selectedYear = selectedYear,
                selectedMonth = selectedMonth,
                mode = mode,
                timeframe = isMtd ? "MTD" : "YTD",
                entities = list,
                summary = new {
                    totalRealization = totalAllHazards,
                    totalTta = totalAllTta,
                    totalKta = totalAllKta,
                    ttaPct = totalAllHazards > 0 ? Math.Round(((double)totalAllTta / totalAllHazards) * 100.0, 1) : 0.0,
                    ktaPct = totalAllHazards > 0 ? Math.Round(((double)totalAllKta / totalAllHazards) * 100.0, 1) : 0.0
                }
            };

            cache.Set(cacheKey, responseData, TimeSpan.FromMinutes(5));
            return Json(responseData);
        }

        private sealed class AreaActivityItemDto
        {
            public DateTime Tanggal { get; set; }
            public string Program { get; set; } = string.Empty; // "Hazard Report", "Inspeksi", "Observasi"
            public string Departemen { get; set; } = "Umum / Lainnya";
            public string Area { get; set; } = "Tidak Terdefinisi";
            public string Lokasi { get; set; } = string.Empty;
            public string DetailLokasi { get; set; } = "Umum";
            public string DetailTemuan { get; set; } = string.Empty;
            public string TindakanPerbaikan { get; set; } = "-";
            public string TingkatResiko { get; set; } = "-";
            public string StatusTemuan { get; set; } = "-";
            public bool IsHazard { get; set; }
            public bool IsInspection { get; set; }
            public bool IsObservation { get; set; }
            public bool IsHighRisk { get; set; }
            public bool IsMedRisk { get; set; }
            public bool IsLowRisk { get; set; }
            public bool IsOpen { get; set; }
            public bool IsClosed { get; set; }
            public string Pelapor { get; set; } = "-";
            public string Nik { get; set; } = "-";
            public string Pja { get; set; } = "-";
        }

        private async Task<(
            int SelectedYear,
            int SelectedMonth,
            bool IsAllYear,
            int EffectiveCompanyId,
            string CompanyName,
            List<object> VisibleCompanies,
            List<string> Departments,
            List<AreaActivityItemDto> AllItems
        )> BuildAreaRiskDepartmentDataAsync(int? year, int? month, int? companyId, string? department)
        {
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;
            bool isAllYear = selectedMonth <= 0;

            var (scopeCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            bool isTopParent = !scopeCompanyId.HasValue || scopeCompanyId.Value == 1 || User.IsInRole("Admin") ||
                               string.Equals(User.FindFirst("Role")?.Value, "Owner", StringComparison.OrdinalIgnoreCase);

            // Default ke perusahaan user yang login (sudut pandang departemen perusahaan masing-masing)
            int effectiveCompanyId = scopeCompanyId ?? 1;
            if (companyId.HasValue && companyId.Value > 0 && (isTopParent || allowedCompanyIds.Contains(companyId.Value)))
            {
                effectiveCompanyId = companyId.Value;
            }

            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            DateTime startDate = isAllYear ? new DateTime(selectedYear, 1, 1) : new DateTime(selectedYear, selectedMonth, 1);
            DateTime endDate = isAllYear ? new DateTime(selectedYear, 12, 31, 23, 59, 59) : startDate.AddMonths(1).AddTicks(-1);

            var allCompanies = await _context.Perusahaans.AsNoTracking()
                .Where(p => p.StatusAktif && !ExcludedCompanies.Ids.Contains(p.PerusahaanId))
                .OrderBy(p => p.NamaPerusahaan)
                .Select(p => new { id = p.PerusahaanId, name = p.NamaPerusahaan })
                .ToListAsync();

            var visibleCompanies = (isTopParent
                ? allCompanies
                : allCompanies.Where(c => allowedCompanyIds.Contains(c.id)).ToList())
                .Select(c => (object)new { c.id, c.name })
                .ToList();

            string companyName = allCompanies.FirstOrDefault(c => c.id == effectiveCompanyId)?.name ?? "Perusahaan";

            var hazardsRaw = await _context.HazardReports.AsNoTracking()
                .Where(h => !h.IsDeleted && h.PerusahaanId == effectiveCompanyId && h.Tanggal >= startDate && h.Tanggal <= endDate)
                .Select(h => new
                {
                    h.Tanggal,
                    h.Departemen,
                    h.Area,
                    h.Lokasi,
                    h.DetilLokasi,
                    h.Temuan,
                    h.Perbaikan,
                    h.TindakanPerbaikan,
                    h.TingkatResiko,
                    h.StatusTemuan,
                    h.Nama,
                    h.Nik,
                    h.Pja
                })
                .ToListAsync();

            var inspectionsRaw = await _context.Inspections.AsNoTracking()
                .Where(i => !i.IsDeleted && i.PerusahaanId == effectiveCompanyId && i.Tanggal >= startDate && i.Tanggal <= endDate)
                .Select(i => new
                {
                    i.Tanggal,
                    i.Departemen,
                    i.Area,
                    i.Lokasi,
                    i.DetilLokasi,
                    i.JenisInspeksi,
                    i.Catatan,
                    i.Nama,
                    i.Nik,
                    i.Pja
                })
                .ToListAsync();

            var observationsRaw = await _context.Observations.AsNoTracking()
                .Where(o => !o.IsDeleted && o.PerusahaanId == effectiveCompanyId && o.Date >= startDate && o.Date <= endDate)
                .Select(o => new
                {
                    o.Date,
                    o.Departemen,
                    o.Area,
                    o.Lokasi,
                    o.DetilLokasi,
                    o.KegiatanYangDiamati,
                    o.Keterangan,
                    o.TingkatResiko,
                    o.HasilObservasi,
                    o.Nama,
                    o.Nik
                })
                .ToListAsync();

            static string NormDept(string? d) => string.IsNullOrWhiteSpace(d) ? "Umum / Lainnya" : d.Trim();
            static string NormArea(string? a) => string.IsNullOrWhiteSpace(a) ? "Tidak Terdefinisi" : a.Trim();
            static string NormSubLoc(string? detil, string? lok) => !string.IsNullOrWhiteSpace(detil) ? detil.Trim() : (!string.IsNullOrWhiteSpace(lok) ? lok.Trim() : "Umum");

            var allItems = new List<AreaActivityItemDto>(hazardsRaw.Count + inspectionsRaw.Count + observationsRaw.Count);

            foreach (var h in hazardsRaw)
            {
                string risk = (h.TingkatResiko ?? "").Trim();
                string st = string.IsNullOrWhiteSpace(h.StatusTemuan) ? "Open" : h.StatusTemuan.Trim();
                bool isHigh = risk.Equals("Tinggi", StringComparison.OrdinalIgnoreCase) || risk.Equals("Kritis", StringComparison.OrdinalIgnoreCase) || risk.Equals("Ekstrim", StringComparison.OrdinalIgnoreCase) || risk.Equals("High", StringComparison.OrdinalIgnoreCase);
                bool isMed = risk.Equals("Sedang", StringComparison.OrdinalIgnoreCase) || risk.Equals("Medium", StringComparison.OrdinalIgnoreCase);
                bool isLow = risk.Equals("Rendah", StringComparison.OrdinalIgnoreCase) || risk.Equals("Low", StringComparison.OrdinalIgnoreCase);
                bool isClosed = IsClosedStatus(st);
                bool isOpen = !isClosed;

                allItems.Add(new AreaActivityItemDto
                {
                    Tanggal = h.Tanggal,
                    Program = "Hazard Report",
                    Departemen = NormDept(h.Departemen),
                    Area = NormArea(h.Area),
                    Lokasi = h.Lokasi?.Trim() ?? "-",
                    DetailLokasi = NormSubLoc(h.DetilLokasi, h.Lokasi),
                    DetailTemuan = string.IsNullOrWhiteSpace(h.Temuan) ? "-" : h.Temuan.Trim(),
                    TindakanPerbaikan = !string.IsNullOrWhiteSpace(h.Perbaikan) ? h.Perbaikan.Trim() : (!string.IsNullOrWhiteSpace(h.TindakanPerbaikan) ? h.TindakanPerbaikan.Trim() : "-"),
                    TingkatResiko = string.IsNullOrWhiteSpace(risk) ? "-" : risk,
                    StatusTemuan = st,
                    IsHazard = true,
                    IsHighRisk = isHigh,
                    IsMedRisk = isMed,
                    IsLowRisk = isLow,
                    IsOpen = isOpen,
                    IsClosed = isClosed,
                    Pelapor = string.IsNullOrWhiteSpace(h.Nama) ? "-" : h.Nama.Trim(),
                    Nik = string.IsNullOrWhiteSpace(h.Nik) ? "-" : h.Nik.Trim(),
                    Pja = string.IsNullOrWhiteSpace(h.Pja) ? "-" : h.Pja.Trim()
                });
            }

            foreach (var i in inspectionsRaw)
            {
                bool hasNote = !string.IsNullOrWhiteSpace(i.Catatan);
                allItems.Add(new AreaActivityItemDto
                {
                    Tanggal = i.Tanggal,
                    Program = "Inspeksi",
                    Departemen = NormDept(i.Departemen),
                    Area = NormArea(i.Area),
                    Lokasi = i.Lokasi?.Trim() ?? "-",
                    DetailLokasi = NormSubLoc(i.DetilLokasi, i.Lokasi),
                    DetailTemuan = string.IsNullOrWhiteSpace(i.JenisInspeksi) ? "Inspeksi Area" : (hasNote ? $"{i.JenisInspeksi.Trim()} — {i.Catatan!.Trim()}" : i.JenisInspeksi.Trim()),
                    TindakanPerbaikan = hasNote ? i.Catatan!.Trim() : "-",
                    TingkatResiko = "-",
                    StatusTemuan = hasNote ? "Ada Catatan" : "Sesuai / Selesai",
                    IsInspection = true,
                    Pelapor = string.IsNullOrWhiteSpace(i.Nama) ? "-" : i.Nama.Trim(),
                    Nik = string.IsNullOrWhiteSpace(i.Nik) ? "-" : i.Nik.Trim(),
                    Pja = string.IsNullOrWhiteSpace(i.Pja) ? "-" : i.Pja.Trim()
                });
            }

            foreach (var o in observationsRaw)
            {
                string hasil = string.IsNullOrWhiteSpace(o.HasilObservasi) ? "Positive" : o.HasilObservasi.Trim();
                string risk = (o.TingkatResiko ?? "").Trim();
                bool hasNote = !string.IsNullOrWhiteSpace(o.Keterangan);
                allItems.Add(new AreaActivityItemDto
                {
                    Tanggal = o.Date,
                    Program = "Observasi",
                    Departemen = NormDept(o.Departemen),
                    Area = NormArea(o.Area),
                    Lokasi = o.Lokasi?.Trim() ?? "-",
                    DetailLokasi = NormSubLoc(o.DetilLokasi, o.Lokasi),
                    DetailTemuan = string.IsNullOrWhiteSpace(o.KegiatanYangDiamati) ? "Observasi Lapangan" : (hasNote ? $"{o.KegiatanYangDiamati.Trim()} — {o.Keterangan!.Trim()}" : o.KegiatanYangDiamati.Trim()),
                    TindakanPerbaikan = hasNote ? o.Keterangan!.Trim() : "-",
                    TingkatResiko = string.IsNullOrWhiteSpace(risk) ? "-" : risk,
                    StatusTemuan = hasil,
                    IsObservation = true,
                    Pelapor = string.IsNullOrWhiteSpace(o.Nama) ? "-" : o.Nama.Trim(),
                    Nik = string.IsNullOrWhiteSpace(o.Nik) ? "-" : o.Nik.Trim(),
                    Pja = "-"
                });
            }

            var departments = allItems
                .Select(x => x.Departemen)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d)
                .ToList();

            if (!string.IsNullOrWhiteSpace(department) && !string.Equals(department, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                allItems = allItems
                    .Where(x => string.Equals(x.Departemen, department.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            return (selectedYear, selectedMonth, isAllYear, effectiveCompanyId, companyName, visibleCompanies, departments, allItems);
        }

        [HttpGet]
        public async Task<IActionResult> GetAreaRiskAnalyticsData(int? year = null, int? month = null, int? companyId = null, string? department = null)
        {
            var data = await BuildAreaRiskDepartmentDataAsync(year, month, companyId, department);
            var items = data.AllItems;

            int totalHazards = items.Count(x => x.IsHazard);
            int totalInspections = items.Count(x => x.IsInspection);
            int totalObservations = items.Count(x => x.IsObservation);
            int totalActivities = items.Count;
            int totalHighRisk = items.Count(x => x.IsHighRisk);
            int totalOpenHazards = items.Count(x => x.IsHazard && x.IsOpen);
            int totalClosedHazards = items.Count(x => x.IsHazard && x.IsClosed);
            double overallCloseRate = totalHazards > 0 ? Math.Round((double)totalClosedHazards / totalHazards * 100.0, 1) : 100.0;

            var deptSummaries = items
                .GroupBy(x => x.Departemen)
                .Select(g =>
                {
                    int hz = g.Count(x => x.IsHazard);
                    int ins = g.Count(x => x.IsInspection);
                    int obs = g.Count(x => x.IsObservation);
                    int openC = g.Count(x => x.IsHazard && x.IsOpen);
                    int closedC = g.Count(x => x.IsHazard && x.IsClosed);
                    int highC = g.Count(x => x.IsHighRisk);
                    double cr = hz > 0 ? Math.Round((double)closedC / hz * 100.0, 1) : 100.0;
                    return new
                    {
                        department = g.Key,
                        hazardCount = hz,
                        inspectionCount = ins,
                        observationCount = obs,
                        totalActivities = g.Count(),
                        highRiskCount = highC,
                        openCount = openC,
                        closedCount = closedC,
                        closeRate = cr,
                        areasCount = g.Select(x => x.Area).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                    };
                })
                .OrderByDescending(d => d.openCount)
                .ThenByDescending(d => d.totalActivities)
                .ToList();

            var areaRows = items
                .GroupBy(x => new { x.Departemen, x.Area })
                .Select(g =>
                {
                    int hz = g.Count(x => x.IsHazard);
                    int ins = g.Count(x => x.IsInspection);
                    int obs = g.Count(x => x.IsObservation);
                    int highR = g.Count(x => x.IsHighRisk);
                    int medR = g.Count(x => x.IsMedRisk);
                    int lowR = g.Count(x => x.IsLowRisk);
                    int openC = g.Count(x => x.IsHazard && x.IsOpen);
                    int closedC = g.Count(x => x.IsHazard && x.IsClosed);
                    double cr = hz > 0 ? Math.Round((double)closedC / hz * 100.0, 1) : 100.0;
                    int score = (highR * 3) + (medR * 2) + lowR + openC;

                    string dangerLevel = "Rendah";
                    string dangerBadge = "risk-badge-low";
                    if (highR >= 10 || openC >= 15 || score >= 60) { dangerLevel = "Kritis"; dangerBadge = "risk-badge-critical"; }
                    else if (highR >= 3 || openC >= 6 || score >= 25) { dangerLevel = "Tinggi"; dangerBadge = "risk-badge-high"; }
                    else if (openC >= 2 || score >= 10) { dangerLevel = "Sedang"; dangerBadge = "risk-badge-medium"; }

                    var topPja = g.Where(x => x.Pja != "-").GroupBy(x => x.Pja).OrderByDescending(pg => pg.Count()).Select(pg => pg.Key).FirstOrDefault() ?? "-";

                    var subLocations = g
                        .GroupBy(x => x.DetailLokasi)
                        .Select(sg =>
                        {
                            int sHz = sg.Count(x => x.IsHazard);
                            int sIns = sg.Count(x => x.IsInspection);
                            int sObs = sg.Count(x => x.IsObservation);
                            int sHigh = sg.Count(x => x.IsHighRisk);
                            int sOpen = sg.Count(x => x.IsHazard && x.IsOpen);
                            int sClosed = sg.Count(x => x.IsHazard && x.IsClosed);
                            double sCr = sHz > 0 ? Math.Round((double)sClosed / sHz * 100.0, 1) : 100.0;
                            string sLvl = sHigh >= 3 || sOpen >= 5 ? "Tinggi" : (sOpen >= 2 || sHigh >= 1 ? "Sedang" : "Rendah");
                            string sBadge = sLvl == "Tinggi" ? "risk-badge-high" : (sLvl == "Sedang" ? "risk-badge-medium" : "risk-badge-low");
                            var sPja = sg.Where(x => x.Pja != "-").GroupBy(x => x.Pja).OrderByDescending(pg => pg.Count()).Select(pg => pg.Key).FirstOrDefault() ?? "-";

                            return new
                            {
                                detailLokasi = sg.Key,
                                hazardCount = sHz,
                                inspectionCount = sIns,
                                observationCount = sObs,
                                totalActivities = sg.Count(),
                                highRisk = sHigh,
                                openCount = sOpen,
                                closedCount = sClosed,
                                closeRate = sCr,
                                dangerLevel = sLvl,
                                dangerBadgeClass = sBadge,
                                pjaName = sPja
                            };
                        })
                        .OrderByDescending(s => s.openCount)
                        .ThenByDescending(s => s.highRisk)
                        .ThenByDescending(s => s.totalActivities)
                        .ToList();

                    return new
                    {
                        rank = 0,
                        department = g.Key.Departemen,
                        areaName = g.Key.Area,
                        subLocationsCount = subLocations.Count,
                        hazardCount = hz,
                        inspectionCount = ins,
                        observationCount = obs,
                        totalActivities = g.Count(),
                        highRisk = highR,
                        mediumRisk = medR,
                        lowRisk = lowR,
                        openCount = openC,
                        closedCount = closedC,
                        closeRate = cr,
                        dangerScore = score,
                        dangerLevel = dangerLevel,
                        dangerBadgeClass = dangerBadge,
                        pjaName = topPja,
                        subLocations = subLocations
                    };
                })
                .OrderByDescending(a => a.openCount)
                .ThenByDescending(a => a.dangerScore)
                .ThenByDescending(a => a.totalActivities)
                .Select((a, idx) => new
                {
                    rank = idx + 1,
                    a.department,
                    a.areaName,
                    a.subLocationsCount,
                    a.hazardCount,
                    a.inspectionCount,
                    a.observationCount,
                    a.totalActivities,
                    a.highRisk,
                    a.mediumRisk,
                    a.lowRisk,
                    a.openCount,
                    a.closedCount,
                    a.closeRate,
                    a.dangerScore,
                    a.dangerLevel,
                    a.dangerBadgeClass,
                    a.pjaName,
                    a.subLocations
                })
                .ToList();

            var topDangerArea = areaRows.FirstOrDefault();

            var followUpItems = items
                .OrderByDescending(x => x.IsHazard && x.IsOpen ? 1 : 0)
                .ThenByDescending(x => x.IsHighRisk ? 1 : 0)
                .ThenByDescending(x => x.Tanggal)
                .Take(400)
                .Select(x => new
                {
                    tanggal = x.Tanggal.ToString("dd MMM yyyy"),
                    tanggalIso = x.Tanggal.ToString("yyyy-MM-dd"),
                    program = x.Program,
                    departemen = x.Departemen,
                    area = x.Area,
                    lokasi = x.Lokasi,
                    detailLokasi = x.DetailLokasi,
                    detailTemuan = x.DetailTemuan,
                    tindakanPerbaikan = x.TindakanPerbaikan,
                    tingkatResiko = x.TingkatResiko,
                    statusTemuan = x.StatusTemuan,
                    isOpen = x.IsOpen,
                    isHighRisk = x.IsHighRisk,
                    pelapor = x.Pelapor,
                    nik = x.Nik,
                    pja = x.Pja
                })
                .ToList();

            return Json(new
            {
                year = data.SelectedYear,
                month = data.SelectedMonth,
                isAllYear = data.IsAllYear,
                companyId = data.EffectiveCompanyId,
                companyName = data.CompanyName,
                companies = data.VisibleCompanies,
                departments = data.Departments,
                selectedDepartment = department ?? "ALL",
                summary = new
                {
                    totalActivities,
                    totalHazards,
                    totalInspections,
                    totalObservations,
                    totalDepartments = deptSummaries.Count,
                    totalAreas = areaRows.Select(a => a.areaName).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    totalHighRisk,
                    totalOpenHazards,
                    totalClosedHazards,
                    overallCloseRate,
                    topAreaName = topDangerArea != null ? $"{topDangerArea.areaName} ({topDangerArea.department})" : "-",
                    topAreaOpen = topDangerArea?.openCount ?? 0,
                    topAreaHighRisk = topDangerArea?.highRisk ?? 0
                },
                deptSummaries,
                areas = areaRows,
                followUpItems
            });
        }

        [HttpGet]
        public async Task<IActionResult> ExportAreaRiskExcel(int? year = null, int? month = null, int? companyId = null, string? department = null)
        {
            var data = await BuildAreaRiskDepartmentDataAsync(year, month, companyId, department);
            var items = data.AllItems;

            string[] monthNames = { "Semua Bulan (YTD)", "Januari", "Februari", "Maret", "April", "Mei", "Juni", "Juli", "Agustus", "September", "Oktober", "November", "Desember" };
            string periodText = data.IsAllYear ? $"Tahun {data.SelectedYear} (YTD)" : $"{monthNames[data.SelectedMonth]} {data.SelectedYear}";
            string deptText = string.IsNullOrWhiteSpace(department) || department == "ALL" ? "Semua Departemen" : department.Trim();

            using var workbook = new XLWorkbook();
            var navy = XLColor.FromHtml("#0F2942");
            var slateDark = XLColor.FromHtml("#1E293B");
            var zebraFill = XLColor.FromHtml("#F1F5F9");
            var borderClr = XLColor.FromHtml("#CBD5E1");

            void ApplyBanner(IXLWorksheet ws, int maxCol, string title, string subtitle)
            {
                ws.Range(1, 1, 1, maxCol).Merge().Value = title;
                ws.Range(2, 1, 2, maxCol).Merge().Value = subtitle;
                var r1 = ws.Range(1, 1, 1, maxCol);
                r1.Style.Fill.BackgroundColor = navy;
                r1.Style.Font.Bold = true;
                r1.Style.Font.FontSize = 14;
                r1.Style.Font.FontColor = XLColor.White;
                r1.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                r1.Style.Alignment.Indent = 1;
                var r2 = ws.Range(2, 1, 2, maxCol);
                r2.Style.Fill.BackgroundColor = navy;
                r2.Style.Font.Italic = true;
                r2.Style.Font.FontSize = 9.5;
                r2.Style.Font.FontColor = XLColor.FromHtml("#E2E8F0");
                r2.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                r2.Style.Alignment.Indent = 1;
                ws.Row(1).Height = 26;
                ws.Row(2).Height = 19;
            }

            var wsExec = workbook.Worksheets.Add("Ringkasan Departemen");
            ApplyBanner(wsExec, 10,
                $"ANALISA RISIKO AREA & FOLLOW-UP SAFETY — {data.CompanyName.ToUpperInvariant()}",
                $"Periode: {periodText} | Filter Departemen: {deptText} | Export: {DateTime.Now:dd MMM yyyy HH:mm}");

            int totHz = items.Count(x => x.IsHazard);
            int totIns = items.Count(x => x.IsInspection);
            int totObs = items.Count(x => x.IsObservation);
            int totOpen = items.Count(x => x.IsHazard && x.IsOpen);
            int totClosed = items.Count(x => x.IsHazard && x.IsClosed);
            double totCr = totHz > 0 ? Math.Round((double)totClosed / totHz * 100.0, 1) : 100.0;

            var kpis = new[]
            {
                (1, 2, "TOTAL AKTIVITAS (HZ+INS+OBS)", items.Count.ToString("N0"), "#0F2942"),
                (3, 4, "HAZARD / INSPEKSI / OBSERVASI", $"{totHz:N0} / {totIns:N0} / {totObs:N0}", "#0F766E"),
                (5, 6, "HAZARD OPEN (PERLU FOLLOW-UP)", totOpen.ToString("N0"), "#DC2626"),
                (7, 8, "HAZARD CLOSED", totClosed.ToString("N0"), "#059669"),
                (9, 10, "CLOSE RATE HAZARD", $"{totCr}%", "#1D4ED8")
            };
            wsExec.Row(4).Height = 20;
            wsExec.Row(5).Height = 28;
            foreach (var (cs, ce, lbl, val, hex) in kpis)
            {
                var h = wsExec.Range(4, cs, 4, ce).Merge();
                h.Value = lbl; h.Style.Fill.BackgroundColor = XLColor.FromHtml(hex); h.Style.Font.Bold = true; h.Style.Font.FontSize = 9; h.Style.Font.FontColor = XLColor.White;
                h.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; h.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                var v = wsExec.Range(5, cs, 5, ce).Merge();
                v.Value = val; v.Style.Fill.BackgroundColor = XLColor.FromHtml("#F8FAFC"); v.Style.Font.Bold = true; v.Style.Font.FontSize = 13; v.Style.Font.FontColor = XLColor.FromHtml(hex);
                v.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; v.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                wsExec.Range(4, cs, 5, ce).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            }

            var deptHeaders = new[] { "No", "Departemen", "Area Aktif", "Hazard Report", "Inspeksi", "Observasi", "Total Aktivitas", "Hazard Open", "Hazard Closed", "% Close Rate" };
            wsExec.Row(7).Height = 25;
            for (int c = 1; c <= deptHeaders.Length; c++)
            {
                var cell = wsExec.Cell(7, c);
                cell.Value = deptHeaders[c - 1];
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }

            var deptGroups = items
                .GroupBy(x => x.Departemen)
                .Select(g => new
                {
                    Dept = g.Key,
                    Areas = g.Select(x => x.Area).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    Hz = g.Count(x => x.IsHazard),
                    Ins = g.Count(x => x.IsInspection),
                    Obs = g.Count(x => x.IsObservation),
                    Tot = g.Count(),
                    Open = g.Count(x => x.IsHazard && x.IsOpen),
                    Closed = g.Count(x => x.IsHazard && x.IsClosed)
                })
                .OrderByDescending(d => d.Open)
                .ThenByDescending(d => d.Tot)
                .ToList();

            int dRow = 8;
            for (int i = 0; i < deptGroups.Count; i++)
            {
                var d = deptGroups[i];
                int rn = dRow + i;
                wsExec.Row(rn).Height = 20;
                wsExec.Cell(rn, 1).Value = i + 1;
                wsExec.Cell(rn, 2).Value = d.Dept;
                wsExec.Cell(rn, 3).Value = d.Areas;
                wsExec.Cell(rn, 4).Value = d.Hz;
                wsExec.Cell(rn, 5).Value = d.Ins;
                wsExec.Cell(rn, 6).Value = d.Obs;
                wsExec.Cell(rn, 7).Value = d.Tot;
                wsExec.Cell(rn, 8).Value = d.Open;
                wsExec.Cell(rn, 9).Value = d.Closed;
                wsExec.Cell(rn, 10).FormulaA1 = $"=IF(D{rn}>0, I{rn}/D{rn}, 1)";
                wsExec.Cell(rn, 10).Style.NumberFormat.Format = "0.0%";
                var bg = (i % 2 == 1) ? zebraFill : XLColor.White;
                wsExec.Range(rn, 1, rn, 10).Style.Fill.BackgroundColor = bg;
                wsExec.Range(rn, 1, rn, 10).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                wsExec.Range(rn, 1, rn, 10).Style.Border.OutsideBorderColor = borderClr;
                wsExec.Cell(rn, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                wsExec.Cell(rn, 2).Style.Font.Bold = true;
                if (d.Open > 0) { wsExec.Cell(rn, 8).Style.Font.Bold = true; wsExec.Cell(rn, 8).Style.Font.FontColor = XLColor.FromHtml("#DC2626"); }
            }
            wsExec.SheetView.FreezeRows(7);
            wsExec.Columns().AdjustToContents(10, 40);

            var wsArea = workbook.Worksheets.Add("Area & Detail Lokasi");
            ApplyBanner(wsArea, 12,
                $"PEMETAAN AREA UTAMA & DETAIL LOKASI PER DEPARTEMEN — {data.CompanyName.ToUpperInvariant()}",
                $"Periode: {periodText} | Jumlah Hazard, Inspeksi, Observasi & Status Close Rate per Titik Lokasi");

            var areaHdrs = new[] { "No", "Departemen", "Area Utama", "Detail Lokasi", "Hazard", "Inspeksi", "Observasi", "Total Aktivitas", "High Risk", "Hazard Open", "Hazard Closed", "% Close Rate" };
            wsArea.Row(4).Height = 25;
            for (int c = 1; c <= areaHdrs.Length; c++)
            {
                var cell = wsArea.Cell(4, c);
                cell.Value = areaHdrs[c - 1];
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }

            var subLocRows = items
                .GroupBy(x => new { x.Departemen, x.Area, x.DetailLokasi })
                .Select(g => new
                {
                    g.Key.Departemen,
                    g.Key.Area,
                    g.Key.DetailLokasi,
                    Hz = g.Count(x => x.IsHazard),
                    Ins = g.Count(x => x.IsInspection),
                    Obs = g.Count(x => x.IsObservation),
                    Tot = g.Count(),
                    High = g.Count(x => x.IsHighRisk),
                    Open = g.Count(x => x.IsHazard && x.IsOpen),
                    Closed = g.Count(x => x.IsHazard && x.IsClosed)
                })
                .OrderByDescending(x => x.Open)
                .ThenByDescending(x => x.High)
                .ThenByDescending(x => x.Tot)
                .ToList();

            for (int i = 0; i < subLocRows.Count; i++)
            {
                var s = subLocRows[i];
                int rn = 5 + i;
                wsArea.Row(rn).Height = 20;
                wsArea.Cell(rn, 1).Value = i + 1;
                wsArea.Cell(rn, 2).Value = s.Departemen;
                wsArea.Cell(rn, 3).Value = s.Area;
                wsArea.Cell(rn, 4).Value = s.DetailLokasi;
                wsArea.Cell(rn, 5).Value = s.Hz;
                wsArea.Cell(rn, 6).Value = s.Ins;
                wsArea.Cell(rn, 7).Value = s.Obs;
                wsArea.Cell(rn, 8).Value = s.Tot;
                wsArea.Cell(rn, 9).Value = s.High;
                wsArea.Cell(rn, 10).Value = s.Open;
                wsArea.Cell(rn, 11).Value = s.Closed;
                wsArea.Cell(rn, 12).FormulaA1 = $"=IF(E{rn}>0, K{rn}/E{rn}, 1)";
                wsArea.Cell(rn, 12).Style.NumberFormat.Format = "0.0%";
                var bg = (i % 2 == 1) ? zebraFill : XLColor.White;
                wsArea.Range(rn, 1, rn, 12).Style.Fill.BackgroundColor = bg;
                wsArea.Range(rn, 1, rn, 12).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                wsArea.Range(rn, 1, rn, 12).Style.Border.OutsideBorderColor = borderClr;
                wsArea.Cell(rn, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                if (s.Open > 0) { wsArea.Cell(rn, 10).Style.Font.Bold = true; wsArea.Cell(rn, 10).Style.Font.FontColor = XLColor.FromHtml("#DC2626"); }
            }
            wsArea.SheetView.FreezeRows(4);
            if (subLocRows.Count > 0) wsArea.Range(4, 1, 4 + subLocRows.Count, 12).SetAutoFilter();
            wsArea.Columns().AdjustToContents(10, 42);

            var wsLog = workbook.Worksheets.Add("Log Follow-Up Temuan");
            ApplyBanner(wsLog, 13,
                $"LOG DETAIL TEMUAN & AKTIVITAS SAFETY (FOLLOW-UP) — {data.CompanyName.ToUpperInvariant()}",
                $"Periode: {periodText} | Mencakup Tanggal, Program (Hazard/Inspeksi/Observasi), Detail Temuan & Status untuk Follow-Up Team Safety");

            var logHdrs = new[] { "No", "Tanggal", "Program", "Departemen", "Area Utama", "Lokasi", "Detail Lokasi", "Detail Temuan / Kegiatan", "Tindakan / Catatan", "Tingkat Risiko", "Status Temuan", "Pelapor (NIK)", "PJA" };
            wsLog.Row(4).Height = 25;
            for (int c = 1; c <= logHdrs.Length; c++)
            {
                var cell = wsLog.Cell(4, c);
                cell.Value = logHdrs[c - 1];
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }

            var orderedItems = items
                .OrderByDescending(x => x.IsHazard && x.IsOpen ? 1 : 0)
                .ThenByDescending(x => x.IsHighRisk ? 1 : 0)
                .ThenByDescending(x => x.Tanggal)
                .ToList();

            for (int i = 0; i < orderedItems.Count; i++)
            {
                var x = orderedItems[i];
                int rn = 5 + i;
                wsLog.Row(rn).Height = 22;
                wsLog.Cell(rn, 1).Value = i + 1;
                wsLog.Cell(rn, 2).Value = x.Tanggal;
                wsLog.Cell(rn, 2).Style.DateFormat.Format = "dd-MMM-yyyy";
                wsLog.Cell(rn, 3).Value = x.Program;
                wsLog.Cell(rn, 4).Value = x.Departemen;
                wsLog.Cell(rn, 5).Value = x.Area;
                wsLog.Cell(rn, 6).Value = x.Lokasi;
                wsLog.Cell(rn, 7).Value = x.DetailLokasi;
                wsLog.Cell(rn, 8).Value = x.DetailTemuan;
                wsLog.Cell(rn, 9).Value = x.TindakanPerbaikan;
                wsLog.Cell(rn, 10).Value = x.TingkatResiko;
                wsLog.Cell(rn, 11).Value = x.StatusTemuan;
                wsLog.Cell(rn, 12).Value = $"{x.Pelapor} ({x.Nik})";
                wsLog.Cell(rn, 13).Value = x.Pja;

                var bg = (i % 2 == 1) ? zebraFill : XLColor.White;
                wsLog.Range(rn, 1, rn, 13).Style.Fill.BackgroundColor = bg;
                wsLog.Range(rn, 1, rn, 13).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                wsLog.Range(rn, 1, rn, 13).Style.Border.OutsideBorderColor = borderClr;
                wsLog.Range(rn, 1, rn, 13).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                wsLog.Cell(rn, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                wsLog.Cell(rn, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                wsLog.Cell(rn, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                wsLog.Cell(rn, 8).Style.Alignment.WrapText = true;
                wsLog.Cell(rn, 9).Style.Alignment.WrapText = true;

                if (x.IsOpen)
                {
                    wsLog.Cell(rn, 11).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEE2E2");
                    wsLog.Cell(rn, 11).Style.Font.FontColor = XLColor.FromHtml("#991B1B");
                    wsLog.Cell(rn, 11).Style.Font.Bold = true;
                }
                else if (x.IsClosed)
                {
                    wsLog.Cell(rn, 11).Style.Fill.BackgroundColor = XLColor.FromHtml("#DCFCE7");
                    wsLog.Cell(rn, 11).Style.Font.FontColor = XLColor.FromHtml("#166534");
                    wsLog.Cell(rn, 11).Style.Font.Bold = true;
                }
            }
            wsLog.SheetView.FreezeRows(4);
            if (orderedItems.Count > 0) wsLog.Range(4, 1, 4 + orderedItems.Count, 13).SetAutoFilter();
            wsLog.Column(1).Width = 6;
            wsLog.Column(2).Width = 13;
            wsLog.Column(3).Width = 15;
            wsLog.Column(4).Width = 22;
            wsLog.Column(5).Width = 22;
            wsLog.Column(6).Width = 20;
            wsLog.Column(7).Width = 24;
            wsLog.Column(8).Width = 45;
            wsLog.Column(9).Width = 35;
            wsLog.Column(10).Width = 14;
            wsLog.Column(11).Width = 16;
            wsLog.Column(12).Width = 24;
            wsLog.Column(13).Width = 22;

            foreach (var ws in workbook.Worksheets)
            {
                ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
                ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
                ws.PageSetup.FitToPages(1, 0);
            }

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            var content = stream.ToArray();
            string safeCompName = data.CompanyName.Replace(" ", "_").Replace(".", "");
            string fileName = $"Analisa_Risiko_Departemen_{safeCompName}_{data.SelectedYear}_{(data.IsAllYear ? "YTD" : data.SelectedMonth.ToString("D2"))}.xlsx";
            return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
        }

        [HttpGet]
        [Route("/Performance")]
        [Route("/Performance/Index")]
        public async Task<IActionResult> Index(int? year = null, int? month = null)
        {
            ViewData["HeaderTitle"] = "Pencapaian SAP";
            ViewData["ActiveTab"] = "Performance";
            
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;
            ViewBag.SelectedYear = selectedYear;
            ViewBag.SelectedMonth = selectedMonth;

            var userNik = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value?.Trim();
            var userCompanyIdClaim = User.FindFirst("CompanyId")?.Value;
            int? userCompanyId = int.TryParse(userCompanyIdClaim, out int userCid) && userCid > 0 ? userCid : (int?)null;
            var (companyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            
            var cache = HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            var cacheKey = $"PerformanceIndexStats_{userNik}_{companyId}_{string.Join(",", allowedCompanyIds)}";
            
            if (cache.TryGetValue(cacheKey, out Dictionary<string, object?>? cachedViewData) && cachedViewData != null)
            {
                foreach (var kvp in cachedViewData)
                {
                    ViewData[kvp.Key] = kvp.Value;
                }
                return View();
            }
            // Date ranges
            var now = DateTime.Now;
            var startOfWeek = DateTime.Today.AddDays(-6); // rolling 7 calendar days (today inclusive)
            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddTicks(-1);
            var startOfYear = startOfMonth; // Filter YTD views to MTD to optimize performance
            var trendStart = new DateTime(now.Year, now.Month, 1).AddMonths(-5);
            var baseStartDate = trendStart < startOfYear ? trendStart : startOfYear;

            var isAdmin = User.IsInRole("Admin");
            var jobTitle = User.FindFirst("JobTitle")?.Value;
            var department = User.FindFirst("Department")?.Value;
            bool isSafetyRole = CheckIsSafetyRole(jobTitle, department, isAdmin);
            var allCompanies = await _context.Perusahaans.Where(p => p.StatusAktif).ToListAsync();

            // 1. Total Karyawan Aktif
            var totalKaryawan = await _context.Karyawans
                .CountAsync(k => k.StatusAktif && (companyId == null || allowedCompanyIds.Contains(k.IdPerusahaan)) && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonth));

            var activeKaryawanList = await _context.Karyawans.AsNoTracking()
                .Where(k => k.StatusAktif && (companyId == null || allowedCompanyIds.Contains(k.IdPerusahaan)) && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonth))
                .ToListAsync();

            var activeKaryawanIds = activeKaryawanList.Select(k => k.IdKaryawan).ToList();
            var targetMappingCompany = await _context.KaryawanJabatanMappings.AsNoTracking()
                .Where(m => activeKaryawanIds.Contains(m.KaryawanId))
                .ToListAsync();
            var targetMappingCompanyDict = targetMappingCompany.ToDictionary(m => m.KaryawanId);

            var activeNiks = activeKaryawanList.Select(k => k.NoNik).Where(nik => !string.IsNullOrEmpty(nik)).ToList();
            var activeRosters = await _context.Rosters.AsNoTracking()
                .Where(r => activeNiks.Contains(r.Nik))
                .ToListAsync();
            var activeRostersByNik = activeRosters
                .GroupBy(r => r.Nik, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            int ScaleTargetIndex(int baseTarget, double rat, int daysOnsite)
            {
                if (baseTarget == 0) return 0;
                if (daysOnsite == 0) return 0;
                int scaled = (int)Math.Round(baseTarget * rat, MidpointRounding.AwayFromZero);
                return Math.Max(scaled, 1);
            }

            int totalDaysInMonthM = DateTime.DaysInMonth(selectedYear, selectedMonth);

            int monthlyTarget = 0;
            foreach (var emp in activeKaryawanList)
            {
                int hTar = 0, insTar = 0, stTar = 0, obsTar = 0, cTar = 0;
                if (targetMappingCompanyDict.TryGetValue(emp.IdKaryawan, out var t))
                {
                    hTar = t.TargetHazardReport ?? 2;
                    insTar = t.TargetInspeksi ?? 1;
                    stTar = t.TargetSafetyTalk ?? 1;
                    obsTar = t.TargetObservasi ?? 0;
                    cTar = t.TargetCoaching ?? 0;
                }

                if (hTar + insTar + stTar + obsTar + cTar == 0)
                {
                    continue;
                }

                var nik = (emp.NoNik ?? string.Empty).Trim();

                DateTime effectiveEmpStart = (emp.TanggalMasuk.HasValue && emp.TanggalMasuk.Value > startOfMonth)
                    ? emp.TanggalMasuk.Value
                    : startOfMonth;

                int onsiteDays = totalDaysInMonthM;
                bool hasRoster = false;

                var relevantRosters = (!string.IsNullOrEmpty(nik) && activeRostersByNik.TryGetValue(nik, out var empRosters) && empRosters != null)
                    ? empRosters.Where(r => r.AwalDinas.Date <= endOfMonth.Date && (r.AkhirCuti.Date >= startOfMonth.Date || r.AkhirDinas.Date >= startOfMonth.Date)).ToList()
                    : null;

                if (relevantRosters != null && relevantRosters.Count > 0)
                {
                    hasRoster = true;
                    int computedOnsite = 0;
                    for (var cur = effectiveEmpStart.Date; cur <= endOfMonth.Date; cur = cur.AddDays(1))
                    {
                        bool isTugas = relevantRosters.Any(r => r.TipeRoster == "TUGAS" && r.AwalDinas.Date <= cur && cur <= r.AkhirDinas.Date);
                        if (!isTugas)
                        {
                            bool isDinas = relevantRosters.Any(r => r.TipeRoster != "TUGAS" && r.AwalDinas.Date <= cur && cur <= r.AkhirDinas.Date);
                            if (isDinas)
                            {
                                computedOnsite++;
                            }
                        }
                    }
                    onsiteDays = Math.Min(computedOnsite, totalDaysInMonthM);
                }
                else if (effectiveEmpStart > startOfMonth)
                {
                    hasRoster = true;
                    onsiteDays = (endOfMonth.Date - effectiveEmpStart.Date).Days + 1;
                }

                double ratio = hasRoster ? (double)onsiteDays / totalDaysInMonthM : 1.0;

                int mtdTgtH = hasRoster ? ScaleTargetIndex(hTar, ratio, onsiteDays) : hTar;
                int mtdTgtI = hasRoster ? ScaleTargetIndex(insTar, ratio, onsiteDays) : insTar;
                int mtdTgtST = hasRoster ? ScaleTargetIndex(stTar, ratio, onsiteDays) : stTar;
                int mtdTgtO = hasRoster ? ScaleTargetIndex(obsTar, ratio, onsiteDays) : obsTar;
                int mtdTgtC = hasRoster ? ScaleTargetIndex(cTar, ratio, onsiteDays) : cTar;

                monthlyTarget += (mtdTgtH + mtdTgtI + mtdTgtST + mtdTgtO + mtdTgtC);
            }

            int weeklyTarget = (int)Math.Round(monthlyTarget / 4.0, MidpointRounding.AwayFromZero);
            if (weeklyTarget < 1 && monthlyTarget > 0) weeklyTarget = 1;



            // Submissions query - filtered by baseStartDate to optimize performance
            var hazards = _context.HazardReports.Where(h => !h.IsDeleted && h.Tanggal >= baseStartDate && (companyId == null || (h.PerusahaanId.HasValue && allowedCompanyIds.Contains(h.PerusahaanId.Value))));
            var inspections = _context.Inspections.Where(i => !i.IsDeleted && i.Tanggal >= baseStartDate && (companyId == null || (i.PerusahaanId.HasValue && allowedCompanyIds.Contains(i.PerusahaanId.Value))));
            var safetyTalks = _context.SafetyTalks.Where(s => !s.IsDeleted && s.Tanggal >= baseStartDate && (companyId == null || (s.PerusahaanId.HasValue && allowedCompanyIds.Contains(s.PerusahaanId.Value))));
            var p5ms = _context.P5ms.Where(p => !p.IsDeleted && p.Tanggal >= baseStartDate && (companyId == null || (p.PerusahaanId.HasValue && allowedCompanyIds.Contains(p.PerusahaanId.Value))));
            var coachings = _context.Coachings.Where(c => !c.IsDeleted && c.CreatedAt >= baseStartDate && (companyId == null || (c.PerusahaanId.HasValue && allowedCompanyIds.Contains(c.PerusahaanId.Value))));

            var openHazardsBase = _context.HazardReports.Where(h => !h.IsDeleted && h.StatusTemuan == "Open" && (companyId == null || (h.PerusahaanId.HasValue && allowedCompanyIds.Contains(h.PerusahaanId.Value))));

            var observationsQuery = _context.Observations.Where(o => !o.IsDeleted && o.CreatedAt >= baseStartDate);
            if (companyId.HasValue)
            {
                var allowedIds = allowedCompanyIds;
                observationsQuery = from o in observationsQuery
                                    join k in _context.Karyawans on o.Nik equals k.NoNik
                                    where allowedIds.Contains(k.IdPerusahaan)
                                    select o;
            }

            // 2. Realisasi Minggu Ini
            int weekHazards = await hazards.Where(h => h.Tanggal >= startOfWeek).Select(h => new { h.Nik, h.Tanggal, h.Waktu }).Distinct().CountAsync();
            int weekInspections = await inspections.Where(i => i.Tanggal >= startOfWeek).Select(i => new { i.Nik, i.Tanggal, i.Waktu }).Distinct().CountAsync();
            var rawWeekST = await safetyTalks.Where(s => s.Tanggal >= startOfWeek).Select(s => new { s.Nik, s.Tanggal }).Distinct().ToListAsync();
            int weekSafetyTalks = rawWeekST.Count;
            int weekP5ms = await p5ms.Where(p => p.Tanggal >= startOfWeek).Select(p => new { p.Nik, p.Tanggal, p.Waktu }).Distinct().CountAsync();
            int weekCoachings = await coachings.Where(c => c.CreatedAt >= startOfWeek).Select(c => new { c.Nik, c.Tanggal, c.Waktu }).Distinct().CountAsync();
            int weekObservations = await observationsQuery.Where(o => o.CreatedAt >= startOfWeek).Select(o => new { o.Nik, o.Date, o.KegiatanYangDiamati }).Distinct().CountAsync();
            int weekTotal = weekHazards + weekInspections + weekSafetyTalks + weekCoachings + weekObservations;

            // 3. Realisasi Bulan Ini
            int monthHazards = await hazards.Where(h => h.Tanggal >= startOfMonth).Select(h => new { h.Nik, h.Tanggal, h.Waktu }).Distinct().CountAsync();
            int monthInspections = await inspections.Where(i => i.Tanggal >= startOfMonth).Select(i => new { i.Nik, i.Tanggal, i.Waktu }).Distinct().CountAsync();
            var rawMonthST = await safetyTalks.Where(s => s.Tanggal >= startOfMonth).Select(s => new { s.Nik, s.Tanggal }).Distinct().ToListAsync();
            int monthSafetyTalks = rawMonthST.Count;
            int monthP5ms = await p5ms.Where(p => p.Tanggal >= startOfMonth).Select(p => new { p.Nik, p.Tanggal, p.Waktu }).Distinct().CountAsync();
            int monthCoachings = await coachings.Where(c => c.CreatedAt >= startOfMonth).Select(c => new { c.Nik, c.Tanggal, c.Waktu }).Distinct().CountAsync();
            int monthObservations = await observationsQuery.Where(o => o.CreatedAt >= startOfMonth).Select(o => new { o.Nik, o.Date, o.KegiatanYangDiamati }).Distinct().CountAsync();
            int monthTotal = monthHazards + monthInspections + monthSafetyTalks + monthCoachings + monthObservations;

            // Incident Pyramid from the same source used by Incident/Index (published incidents)
            var endOfYear = new DateTime(now.Year, 12, 31, 23, 59, 59);
            var incidentBaseQuery = _context.IncidentNewsList.Where(i => i.IsPublished && (companyId == null || (i.PerusahaanId.HasValue && allowedCompanyIds.Contains(i.PerusahaanId.Value))));
            var incidentIndexTotal = await incidentBaseQuery.CountAsync();

            var actualStartOfYear = new DateTime(selectedYear, 1, 1);
            var incidentYearData = await incidentBaseQuery
                .Where(i => (i.TanggalKejadian ?? i.CreatedAt) >= actualStartOfYear && (i.TanggalKejadian ?? i.CreatedAt) <= endOfYear)
                .Select(i => new { i.Kategori, i.Judul, i.Konten })
                .ToListAsync();

            string BuildIncidentText(string? kategori, string? judul, string? konten)
            {
                return string.Join(" ", new[] { kategori ?? string.Empty, judul ?? string.Empty, konten ?? string.Empty })
                    .ToLowerInvariant();
            }

            string ResolveIncidentCategory(string? kategori, string? judul, string? konten)
            {
                var k = (kategori ?? string.Empty).Trim();
                if (k.Equals("Fatality", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("Fatal", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("Mati", StringComparison.OrdinalIgnoreCase))
                {
                    return "Fatality";
                }
                if (k.Equals("First Aid Injury", StringComparison.OrdinalIgnoreCase))
                {
                    return "First Aid Injury";
                }
                if (k.Equals("Kebakaran", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("Fire", StringComparison.OrdinalIgnoreCase))
                {
                    return "Kebakaran";
                }
                if (k.Equals("Medical Treatment Injury", StringComparison.OrdinalIgnoreCase))
                {
                    return "Medical Treatment Injury";
                }
                if (k.Equals("Near Miss", StringComparison.OrdinalIgnoreCase))
                {
                    return "Near Miss";
                }
                if (k.Equals("Property Damage", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("Property Damaged", StringComparison.OrdinalIgnoreCase))
                {
                    return "Property Damage";
                }

                var text = BuildIncidentText(kategori, judul, konten);
                if (text.Contains("meninggal") || text.Contains("death") || text.Contains("fatal")) return "Fatality";
                if (text.Contains("kebakaran") || text.Contains("fire")) return "Kebakaran";
                if (text.Contains("medical treatment") || text.Contains("rawat jalan") || text.Contains("klinik") || text.Contains("dokter")) return "Medical Treatment Injury";
                if (text.Contains("first aid") || text.Contains("p3k") || text.Contains("pertolongan pertama")) return "First Aid Injury";
                if (text.Contains("property") || text.Contains("damage") || text.Contains("damaged") || text.Contains("kerusakan") || text.Contains("aset") || text.Contains("alat rusak")) return "Property Damage";
                if (text.Contains("near miss") || text.Contains("nyaris") || text.Contains("hampir celaka")) return "Near Miss";

                return "Near Miss";
            }

            int incidentNearMiss = 0;
            int incidentPropertyDamage = 0;
            int incidentFirstAidInjury = 0;
            int incidentMedicalTreatmentInjury = 0;
            int incidentKebakaran = 0;
            int incidentFatality = 0;

            foreach (var item in incidentYearData)
            {
                var canonicalCategory = ResolveIncidentCategory(item.Kategori, item.Judul, item.Konten);
                switch (canonicalCategory)
                {
                    case "Fatality":
                        incidentFatality++;
                        break;
                    case "First Aid Injury":
                        incidentFirstAidInjury++;
                        break;
                    case "Kebakaran":
                        incidentKebakaran++;
                        break;
                    case "Medical Treatment Injury":
                        incidentMedicalTreatmentInjury++;
                        break;
                    case "Property Damage":
                        incidentPropertyDamage++;
                        break;
                    default:
                        incidentNearMiss++;
                        break;
                }
            }

            ViewBag.IncidentIndexTotal = incidentIndexTotal;
            ViewBag.IncidentYearTotal = incidentYearData.Count;

            // 4. Open Hazards breakdown by Risk Level (Low/Medium/High/Extreme)
            // Scoped list keeps existing behavior for KPI cards that follow user/company access scope.
            var openHazardsList = await openHazardsBase.Where(h => h.TingkatResiko != null).Select(h => h.TingkatResiko).ToListAsync();

            // Safety pyramid must show all companies regardless of login scope and status.
            var riskHazardsListAllCompanies = await _context.HazardReports
                .Where(h => !h.IsDeleted && h.StatusTemuan == "Open" && h.TingkatResiko != null && h.Tanggal >= startOfYear)
                .Select(h => h.TingkatResiko)
                .ToListAsync();

            int safetyOpenExtreme = riskHazardsListAllCompanies.Count(r => string.Equals(r, "Extreme", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Sangat Berat", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Ekstrim", StringComparison.OrdinalIgnoreCase));
            int safetyOpenHigh = riskHazardsListAllCompanies.Count(r => string.Equals(r, "High", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Berat", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Tinggi", StringComparison.OrdinalIgnoreCase));
            int safetyOpenMedium = riskHazardsListAllCompanies.Count(r => string.Equals(r, "Medium", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Sedang", StringComparison.OrdinalIgnoreCase));
            int safetyOpenLow = riskHazardsListAllCompanies.Count(r => string.Equals(r, "Low", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Ringan", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Rendah", StringComparison.OrdinalIgnoreCase));

            int openInsiden = openHazardsList.Count(r => string.Equals(r, "Insiden", StringComparison.OrdinalIgnoreCase));
            int openKritis = openHazardsList.Count(r => string.Equals(r, "Kritis", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Critical", StringComparison.OrdinalIgnoreCase));
            int openExtreme = openHazardsList.Count(r => string.Equals(r, "Extreme", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Sangat Berat", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Ekstrim", StringComparison.OrdinalIgnoreCase));
            int openHigh = openHazardsList.Count(r => string.Equals(r, "High", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Berat", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Tinggi", StringComparison.OrdinalIgnoreCase));
            int openMedium = openHazardsList.Count(r => string.Equals(r, "Medium", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Sedang", StringComparison.OrdinalIgnoreCase));
            int openLow = openHazardsList.Count(r => string.Equals(r, "Low", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Ringan", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Rendah", StringComparison.OrdinalIgnoreCase));

            // 5. Total Open vs Closed Hazards
            int totalOpenHazards = await openHazardsBase.CountAsync();
            int totalClosedHazards = await hazards.CountAsync(h => h.StatusTemuan == "Closed");

            // 5a. Monitoring Metrics
            int totalHazards = totalOpenHazards + totalClosedHazards;
            double complianceClose = totalHazards > 0 ? (double)totalClosedHazards / totalHazards * 100 : 0;

            var overdueDate = DateTime.Now.AddDays(-14);
            int overdueHazards = await hazards.CountAsync(h => h.StatusTemuan == "Open" && h.Tanggal < overdueDate);
            double overdueRate = totalOpenHazards > 0 ? (double)overdueHazards / totalOpenHazards * 100 : 0;

            int highRiskOpen = openExtreme + openHigh;
            double complianceRisk = totalOpenHazards > 0 ? (double)highRiskOpen / totalOpenHazards * 100 : 0;

            var allHazardRisks = await hazards.Where(h => h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth).Select(h => new { h.StatusTemuan, h.TingkatResiko }).ToListAsync();
            int GetRiskWeight(string? r) {
                if (string.IsNullOrEmpty(r)) return 0;
                if (r.Contains("Extreme", StringComparison.OrdinalIgnoreCase) || r.Contains("Ekstrim", StringComparison.OrdinalIgnoreCase) || r.Contains("Sangat Berat", StringComparison.OrdinalIgnoreCase)) return 4;
                if (r.Contains("Kritis", StringComparison.OrdinalIgnoreCase) || r.Contains("Critical", StringComparison.OrdinalIgnoreCase)) return 4;
                if (r.Contains("High", StringComparison.OrdinalIgnoreCase) || r.Contains("Tinggi", StringComparison.OrdinalIgnoreCase) || r.Contains("Berat", StringComparison.OrdinalIgnoreCase)) return 3;
                if (r.Contains("Medium", StringComparison.OrdinalIgnoreCase) || r.Contains("Sedang", StringComparison.OrdinalIgnoreCase)) return 2;
                if (r.Contains("Low", StringComparison.OrdinalIgnoreCase) || r.Contains("Rendah", StringComparison.OrdinalIgnoreCase) || r.Contains("Ringan", StringComparison.OrdinalIgnoreCase)) return 1;
                return 0;
            }
            int totalRiskWeight = allHazardRisks.Sum(h => GetRiskWeight(h.TingkatResiko));
            int closedRiskWeight = allHazardRisks.Where(h => h.StatusTemuan == "Closed").Sum(h => GetRiskWeight(h.TingkatResiko));
            double rri = totalRiskWeight > 0 ? (double)closedRiskWeight / totalRiskWeight * 100 : 0;

            // RHR is calculated from repeated hazard locations (location-only basis).
            var hazardLocations = await hazards
                .Where(h => !string.IsNullOrWhiteSpace(h.Lokasi) && h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth)
                .Select(h => h.Lokasi!.Trim())
                .ToListAsync();

            var groupedLocations = hazardLocations
                .GroupBy(l => l, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int repeatLocations = groupedLocations.Count(g => g.Count() > 1);
            int totalLocations = groupedLocations.Count;
            double rhr = totalLocations > 0 ? (double)repeatLocations / totalLocations * 100 : 0;

            var topRepeated = groupedLocations
                .Where(g => g.Count() > 1)
                .OrderByDescending(g => g.Count())
                .Take(5)
                .Select(g => new {
                    Label = g.Key,
                    Count = g.Count()
                })
                .ToList();
            
            ViewBag.TopRepeatedLabels = topRepeated.Select(x => x.Label).ToList();
            ViewBag.TopRepeatedData = topRepeated.Select(x => x.Count).ToList();


            var closedHazardsList = await hazards.Where(h => h.StatusTemuan == "Closed" && h.TingkatResiko != null && h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth).Select(h => h.TingkatResiko).ToListAsync();
            int closedKritis = closedHazardsList.Count(r => string.Equals(r, "Kritis", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Critical", StringComparison.OrdinalIgnoreCase));
            int closedExtreme = closedHazardsList.Count(r => string.Equals(r, "Extreme", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Sangat Berat", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Ekstrim", StringComparison.OrdinalIgnoreCase));
            int closedHigh = closedHazardsList.Count(r => string.Equals(r, "High", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Berat", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Tinggi", StringComparison.OrdinalIgnoreCase));
            int highRiskClosed = closedExtreme + closedHigh;
            int totalHighRisk = highRiskOpen + highRiskClosed;
            double highRiskResolution = totalHighRisk > 0 ? (double)highRiskClosed / totalHighRisk * 100 : 0;

            // 5b. Extra Professional Graphs Data - Hazard KTA vs TTA (MTD & YTD)
            var allKategoriMtd = await hazards.Where(h => h.KategoriBahaya != null && h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth).Select(h => h.KategoriBahaya).ToListAsync();
            int unsafeActCountMtd = allKategoriMtd.Count(k => k != null && (k.Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || k.Contains("Act", StringComparison.OrdinalIgnoreCase) || k.Contains("TTA", StringComparison.OrdinalIgnoreCase)));
            int unsafeConditionCountMtd = allKategoriMtd.Count(k => k != null && (k.Contains("Kondisi", StringComparison.OrdinalIgnoreCase) || k.Contains("Condition", StringComparison.OrdinalIgnoreCase) || k.Contains("KTA", StringComparison.OrdinalIgnoreCase) || k.Contains("KTC", StringComparison.OrdinalIgnoreCase)));

            var allKategoriYtd = await hazards.Where(h => h.KategoriBahaya != null && h.Tanggal >= actualStartOfYear && h.Tanggal <= endOfMonth).Select(h => h.KategoriBahaya).ToListAsync();
            int unsafeActCountYtd = allKategoriYtd.Count(k => k != null && (k.Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || k.Contains("Act", StringComparison.OrdinalIgnoreCase) || k.Contains("TTA", StringComparison.OrdinalIgnoreCase)));
            int unsafeConditionCountYtd = allKategoriYtd.Count(k => k != null && (k.Contains("Kondisi", StringComparison.OrdinalIgnoreCase) || k.Contains("Condition", StringComparison.OrdinalIgnoreCase) || k.Contains("KTA", StringComparison.OrdinalIgnoreCase) || k.Contains("KTC", StringComparison.OrdinalIgnoreCase)));

            var topAreas = await hazards.Where(h => !string.IsNullOrEmpty(h.Area) && h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth)
                                        .GroupBy(h => h.Area)
                                        .Select(g => new { Area = g.Key, Count = g.Count() })
                                        .OrderByDescending(x => x.Count)
                                        .Take(5)
                                        .ToListAsync();

            // 6. Leaderboard Perusahaan
            var allKaryawans = await _context.Karyawans
                .Where(k => k.StatusAktif && !ExcludedCompanies.Ids.Contains(k.IdPerusahaan) && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonth))
                .ToListAsync();

            var mappingsDict = new Dictionary<int, KaryawanJabatanMappingPreviewView>();
            foreach (var m in targetMappingCompany)
            {
                mappingsDict[m.KaryawanId] = m;
            }

            var employeeTargets = new Dictionary<int, (int hTar, int insTar, int stTar, int obsTar, int cTar, int p5mTar, int total)>();
            var employeeTargetsByNik = new Dictionary<string, (int hTar, int insTar, int stTar, int obsTar, int cTar, int p5mTar, int total)>(StringComparer.OrdinalIgnoreCase);

            foreach (var k in allKaryawans)
            {
                int hTar = 2;
                int insTar = 1;
                int stTar = 1;
                int obsTar = 0;
                int cTar = 0;
                int p5mTar = 1;

                if (mappingsDict.TryGetValue(k.IdKaryawan, out var m))
                {
                    hTar = m.TargetHazardReport ?? 2;
                    insTar = m.TargetInspeksi ?? 1;
                    stTar = m.TargetSafetyTalk ?? 1;
                    obsTar = m.TargetObservasi ?? 0;
                    cTar = m.TargetCoaching ?? 0;
                }

                int totalTar = hTar + insTar + stTar + obsTar + cTar; // Exclude p5mTar from overall SAP calculation
                employeeTargets[k.IdKaryawan] = (hTar, insTar, stTar, obsTar, cTar, p5mTar, totalTar);

                var cleanNik = (k.NoNik ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(cleanNik))
                {
                    employeeTargetsByNik[cleanNik] = (hTar, insTar, stTar, obsTar, cTar, p5mTar, totalTar);
                }
            }

            // MTD: company leaderboard uses same basis as hierarchy (capped per-employee per-category)
            var compHazardsNik = (await _context.HazardReports
                .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && h.Tanggal >= startOfMonth && !ExcludedCompanies.Ids.Contains(h.PerusahaanId!.Value) && h.Nik != null)
                .Select(h => new { CompId = h.PerusahaanId!.Value, Nik = h.Nik.Trim(), h.Tanggal, h.Waktu, h.Lokasi })
                .Distinct()
                .ToListAsync())
                .Select(h => new { h.CompId, h.Nik })
                .ToList();
            var compInspNik = (await _context.Inspections
                .Where(i => !i.IsDeleted && i.PerusahaanId.HasValue && i.Tanggal >= startOfMonth && !ExcludedCompanies.Ids.Contains(i.PerusahaanId!.Value) && i.Nik != null)
                .Select(i => new { CompId = i.PerusahaanId!.Value, Nik = i.Nik.Trim(), i.Tanggal, i.Waktu })
                .Distinct()
                .ToListAsync())
                .Select(i => new { i.CompId, i.Nik })
                .ToList();
            var rawCompST = await _context.SafetyTalks
                .Where(s => !s.IsDeleted && s.PerusahaanId.HasValue && s.Tanggal >= startOfMonth && !ExcludedCompanies.Ids.Contains(s.PerusahaanId!.Value) && s.Nik != null)
                .Select(s => new { CompId = s.PerusahaanId!.Value, Nik = s.Nik.Trim(), s.Tanggal })
                .ToListAsync();
            var compSTNik = rawCompST
                .Select(s => new { s.CompId, s.Nik })
                .ToList();
            var compP5mNik = (await _context.P5ms
                .Where(p => !p.IsDeleted && p.PerusahaanId.HasValue && p.Tanggal >= startOfMonth && !ExcludedCompanies.Ids.Contains(p.PerusahaanId!.Value) && p.Nik != null)
                .Select(p => new { CompId = p.PerusahaanId!.Value, Nik = p.Nik.Trim(), p.Tanggal, p.Waktu })
                .Distinct()
                .ToListAsync())
                .Select(p => new { p.CompId, p.Nik })
                .ToList();
            var compCoaNik = (await _context.Coachings
                .Where(c => !c.IsDeleted && c.PerusahaanId.HasValue && c.CreatedAt >= startOfMonth && !ExcludedCompanies.Ids.Contains(c.PerusahaanId!.Value) && c.Nik != null)
                .Select(c => new { CompId = c.PerusahaanId!.Value, Nik = c.Nik.Trim(), c.Tanggal, c.Waktu })
                .Distinct()
                .ToListAsync())
                .Select(c => new { c.CompId, c.Nik })
                .ToList();
            var compObsNik = (await (from o in _context.Observations
                                     join k in _context.Karyawans on o.Nik equals k.NoNik
                                     where !o.IsDeleted && o.CreatedAt >= startOfMonth && !ExcludedCompanies.Ids.Contains(k.IdPerusahaan) && o.Nik != null
                                     select new { CompId = k.IdPerusahaan, Nik = o.Nik.Trim(), Date = o.Date, o.KegiatanYangDiamati })
                                    .Distinct()
                                    .ToListAsync())
                                    .Select(o => new { o.CompId, o.Nik })
                                    .ToList();

            var leaderboard = new List<CompanyLeaderboardViewModel>();

            int targetHazardTotal = 0;
            int targetInspeksiTotal = 0;
            int targetSafetyTalkTotal = 0;
            int targetObservasiTotal = 0;
            int targetCoachingTotal = 0;
            int targetP5mTotal = 0;

            int realHazardTotal = 0;
            int realInspeksiTotal = 0;
            int realSafetyTalkTotal = 0;
            int realP5mTotal = 0;
            int realCoachingTotal = 0;
            int realObservasiTotal = 0;

            foreach (var c in allCompanies)
            {
                if (!isAdmin && companyId.HasValue && !allowedCompanyIds.Contains(c.PerusahaanId))
                {
                    continue;
                }

                var companyEmps = allKaryawans.Where(k => k.IdPerusahaan == c.PerusahaanId).ToList();
                int empCount = companyEmps.Count;
                if (empCount == 0) continue;

                // MTD actuals per NIK for this company (raw, uncapped)
                var hazByNik = compHazardsNik.Where(x => x.CompId == c.PerusahaanId)
                    .GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var insByNik = compInspNik.Where(x => x.CompId == c.PerusahaanId)
                    .GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var stByNik = compSTNik.Where(x => x.CompId == c.PerusahaanId)
                    .GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var p5mByNik = compP5mNik.Where(x => x.CompId == c.PerusahaanId)
                    .GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var coaByNik = compCoaNik.Where(x => x.CompId == c.PerusahaanId)
                    .GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var obsByNik = compObsNik.Where(x => x.CompId == c.PerusahaanId)
                    .GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                int companyMtdTarget = 0;
                int companyMtdActual = 0;
                int cHaz = 0, cIns = 0, cST = 0, cP5m = 0, cCoa = 0, cObs = 0;

                foreach (var emp in companyEmps)
                {
                    var nik = (emp.NoNik ?? string.Empty).Trim();

                    int hTar = 2, insTar = 1, stTar = 1, obsTar = 0, cTar = 0, p5mTar = 1;
                    if (employeeTargets.TryGetValue(emp.IdKaryawan, out var et))
                    {
                        hTar = et.hTar;
                        insTar = et.insTar;
                        stTar = et.stTar;
                        obsTar = et.obsTar;
                        cTar = et.cTar;
                    }

                    int actH = string.IsNullOrEmpty(nik) ? 0 : (hazByNik.TryGetValue(nik, out var ah) ? ah : 0);
                    int actI = string.IsNullOrEmpty(nik) ? 0 : (insByNik.TryGetValue(nik, out var ai) ? ai : 0);
                    int actST = string.IsNullOrEmpty(nik) ? 0 : (stByNik.TryGetValue(nik, out var ast) ? ast : 0);
                    int actO = string.IsNullOrEmpty(nik) ? 0 : (obsByNik.TryGetValue(nik, out var ao) ? ao : 0);
                    int actC = string.IsNullOrEmpty(nik) ? 0 : (coaByNik.TryGetValue(nik, out var ac) ? ac : 0);
                    int actP5 = string.IsNullOrEmpty(nik) ? 0 : (p5mByNik.TryGetValue(nik, out var ap) ? ap : 0);

                    // Cap per category
                    int cappedH = Math.Min(actH, hTar);
                    int cappedI = Math.Min(actI, insTar);
                    int cappedST = Math.Min(actST, stTar);
                    int cappedO = Math.Min(actO, obsTar);
                    int cappedC = Math.Min(actC, cTar);

                    int empTarget = hTar + insTar + stTar + obsTar + cTar;
                    int empActual = cappedH + cappedI + cappedST + cappedO + cappedC;

                    companyMtdTarget += empTarget;
                    companyMtdActual += empActual;

                    // Raw actuals for type chart (uncapped)
                    cHaz += actH; cIns += actI; cST += actST; cP5m += actP5; cCoa += actC; cObs += actO;

                    // Accumulate MTD targets for type breakdown chart
                    targetHazardTotal += hTar;
                    targetInspeksiTotal += insTar;
                    targetSafetyTalkTotal += stTar;
                    targetObservasiTotal += obsTar;
                    targetCoachingTotal += cTar;
                    targetP5mTotal += p5mTar;
                }

                realHazardTotal += cHaz;
                realInspeksiTotal += cIns;
                realSafetyTalkTotal += cST;
                realP5mTotal += cP5m;
                realCoachingTotal += cCoa;
                realObservasiTotal += cObs;

                double achievementRate = companyMtdTarget > 0 ? Math.Min(100.0, Math.Round((double)companyMtdActual / companyMtdTarget * 100.0, 1)) : 0.0;

                leaderboard.Add(new CompanyLeaderboardViewModel
                {
                    CompanyId = c.PerusahaanId,
                    CompanyName = c.NamaPerusahaan ?? "Unknown",
                    ActiveEmployees = empCount,
                    TotalSubmissions = companyMtdActual,
                    TargetSubmissions = companyMtdTarget,
                    AchievementRate = achievementRate
                });
            }

            ViewBag.SaTypeLabels = new List<string> { "Hazard Report", "Inspeksi", "Safety Talk", "P5M", "Observasi", "Coaching" };
            ViewBag.SaTypeTargetData = new List<int> { targetHazardTotal, targetInspeksiTotal, targetSafetyTalkTotal, targetP5mTotal, targetObservasiTotal, targetCoachingTotal };
            ViewBag.SaTypeRealData = new List<int> { realHazardTotal, realInspeksiTotal, realSafetyTalkTotal, realP5mTotal, realObservasiTotal, realCoachingTotal };

            leaderboard = leaderboard.OrderByDescending(l => l.AchievementRate).Take(10).ToList();
            ViewBag.Leaderboard = leaderboard;
            ViewBag.IsAdmin = isAdmin;

            // 7. Data Trend Bulanan (6 Bulan Terakhir)
            var monthlyTrend = new List<MonthlyTrendViewModel>();
            for (int i = 5; i >= 0; i--)
            {
                var monthStart = new DateTime(now.Year, now.Month, 1).AddMonths(-i);
                var monthEnd = monthStart.AddMonths(1);

                int hCount = await hazards.CountAsync(h => h.Tanggal >= monthStart && h.CreatedAt < monthEnd);
                int iCount = await inspections.CountAsync(i => i.Tanggal >= monthStart && i.CreatedAt < monthEnd);
                int sCount = await safetyTalks.CountAsync(s => s.Tanggal >= monthStart && s.CreatedAt < monthEnd);
                int pCount = await p5ms.CountAsync(p => p.Tanggal >= monthStart && p.CreatedAt < monthEnd);
                int oCount = await observationsQuery.CountAsync(o => o.Date >= monthStart && o.CreatedAt < monthEnd);
                int cCount = await coachings.CountAsync(c => c.CreatedAt >= monthStart && c.CreatedAt < monthEnd);
                int incCount = await incidentBaseQuery.CountAsync(inc => (inc.TanggalKejadian ?? inc.CreatedAt) >= monthStart && (inc.TanggalKejadian ?? inc.CreatedAt) < monthEnd);

                int totalSap = hCount + iCount + sCount + pCount + oCount + cCount;

                monthlyTrend.Add(new MonthlyTrendViewModel
                {
                    MonthLabel = monthStart.ToString("MMM yyyy"),
                    Hazards = hCount,
                    Inspections = iCount,
                    SafetyTalks = sCount,
                    P5ms = pCount,
                    Observations = oCount,
                    Coachings = cCount,
                    TotalSap = totalSap,
                    Incidents = incCount
                });
            }

            // 8. Individual (My) Achievement Stats
            int myHazardsWeek = 0;
            int myInspectionsWeek = 0;
            int mySafetyTalksWeek = 0;
            int myP5msWeek = 0;
            int myObservationsWeek = 0;
            int myCoachingsWeek = 0;

            int myHazardsMonth = 0;
            int myInspectionsMonth = 0;
            int mySafetyTalksMonth = 0;
            int myP5msMonth = 0;
            int myObservationsMonth = 0;
            int myCoachingsMonth = 0;

            int targetHazardReport = 2;
            int targetInspeksi = 1;
            int targetSafetyTalk = 1;
            int targetObservasi = 0;
            int targetCoaching = 0;
            int targetP5m = 1;
            string? kategoriPengawas = null;

            if (!string.IsNullOrEmpty(userNik))
            {
                // Retrieve employee target mapping
                var currentKaryawan = await _context.Karyawans.FirstOrDefaultAsync(k => k.NoNik != null && k.NoNik == userNik && k.StatusAktif);
                if (currentKaryawan != null)
                {
                    ViewBag.KaryawanIdMitra = currentKaryawan.IdKaryawan;
                    var personalInfo = await _context.Personals.FirstOrDefaultAsync(p => p.IdPersonal == currentKaryawan.IdPersonal);
                    if (personalInfo != null)
                    {
                        ViewBag.NamaMitra = personalInfo.NamaLengkap;
                    }

                    var targetMapping = await _context.KaryawanJabatanMappings.FirstOrDefaultAsync(m => m.KaryawanId == currentKaryawan.IdKaryawan);
                    if (targetMapping != null)
                    {
                        targetHazardReport = targetMapping.TargetHazardReport ?? 2;
                        targetInspeksi = targetMapping.TargetInspeksi ?? 1;
                        targetSafetyTalk = targetMapping.TargetSafetyTalk ?? 1;
                        targetObservasi = targetMapping.TargetObservasi ?? 0;
                        targetCoaching = targetMapping.TargetCoaching ?? 0;
                        kategoriPengawas = targetMapping.KategoriPengawas;
                        ViewBag.AlasanTargetZero = targetMapping.AlasanTargetZero;
                    }
                }

                // Scale targets by roster to match Home & League calculations
                int totalDaysInMonth = DateTime.DaysInMonth(startOfMonth.Year, startOfMonth.Month);
                int tugasDays = 0;

                var rosterHistory = await _context.Rosters
                    .Where(r => r.Nik == userNik)
                    .OrderByDescending(r => r.AkhirCuti)
                    .ToListAsync();

                var relevantRoster = rosterHistory?
                    .Where(r => r.AwalDinas.Date <= endOfMonth.Date && (r.AkhirCuti.Date >= startOfMonth.Date || r.AkhirDinas.Date >= startOfMonth.Date))
                    .ToList();

                var indeximSummary = currentKaryawan != null && currentKaryawan.IdPerusahaan == MBS_SAP.Services.IndeximRosterService.IndeximCompanyId
                    ? await _indeximRosterService.GetEmployeeIndeximRosterAsync(userNik, startOfMonth.Year, startOfMonth.Month)
                    : null;

                var indeximSummariesDict = indeximSummary != null
                    ? new Dictionary<string, MBS_SAP.Services.IndeximRosterMonthSummary>(StringComparer.OrdinalIgnoreCase) { [userNik] = indeximSummary }
                    : null;

                DateTime effectiveEmpStart = (currentKaryawan != null && currentKaryawan.TanggalMasuk.HasValue && currentKaryawan.TanggalMasuk.Value > startOfMonth)
                    ? currentKaryawan.TanggalMasuk.Value
                    : startOfMonth;

                var (computedOnsiteDays, hasRoster, _) = ComputeEmployeeOnsiteDays(
                    currentKaryawan?.IdPerusahaan ?? 0,
                    userNik,
                    effectiveEmpStart,
                    startOfMonth,
                    endOfMonth,
                    totalDaysInMonth,
                    relevantRoster,
                    indeximSummariesDict);

                double ratio = hasRoster ? (double)computedOnsiteDays / totalDaysInMonth : 1.0;

                int ScaleTarget(int baseTarget, double rat, int daysOnsite)
                {
                    if (baseTarget == 0) return 0;
                    if (daysOnsite == 0) return 0;
                    int scaled = (int)Math.Round(baseTarget * rat, MidpointRounding.AwayFromZero);
                    return Math.Max(scaled, 1);
                }

                bool isFullyTugasExempt = hasRoster && computedOnsiteDays == 0 && tugasDays > 0;
                if (isFullyTugasExempt)
                {
                    targetHazardReport = 0;
                    targetInspeksi = 0;
                    targetSafetyTalk = 0;
                    targetObservasi = 0;
                    targetCoaching = 0;
                }
                else if (hasRoster)
                {
                    targetHazardReport = ScaleTarget(targetHazardReport, ratio, computedOnsiteDays);
                    targetInspeksi = ScaleTarget(targetInspeksi, ratio, computedOnsiteDays);
                    targetSafetyTalk = ScaleTarget(targetSafetyTalk, ratio, computedOnsiteDays);
                    targetObservasi = ScaleTarget(targetObservasi, ratio, computedOnsiteDays);
                    targetCoaching = ScaleTarget(targetCoaching, ratio, computedOnsiteDays);
                }

                // Personal metrics must always follow logged-in user identity (NIK), not company aggregation.
                var myHazardsQuery = _context.HazardReports.Where(h => !h.IsDeleted && h.Nik != null && h.Nik == userNik);
                var myInspectionsQuery = _context.Inspections.Where(i => !i.IsDeleted && i.Nik != null && i.Nik == userNik);
                var mySafetyTalksQuery = _context.SafetyTalks.Where(s => !s.IsDeleted && s.Nik != null && s.Nik == userNik);
                var myP5msQuery = _context.P5ms.Where(p => !p.IsDeleted && p.Nik != null && p.Nik == userNik);
                var myObservationsQuery = _context.Observations.Where(o => !o.IsDeleted && o.Nik != null && o.Nik == userNik);
                var myCoachingsQuery = _context.Coachings.Where(c => !c.IsDeleted && (c.Nik == userNik || _context.CoachingParticipants.Any(p => p.CoachingId == c.Id && p.Nik == userNik)));

                myHazardsWeek = await myHazardsQuery.CountAsync(h => h.Tanggal >= startOfWeek);
                myInspectionsWeek = await myInspectionsQuery.CountAsync(i => i.Tanggal >= startOfWeek);
                mySafetyTalksWeek = await mySafetyTalksQuery.CountAsync(s => s.Tanggal >= startOfWeek);
                myP5msWeek = await myP5msQuery.CountAsync(p => p.Tanggal >= startOfWeek);
                myObservationsWeek = await myObservationsQuery.CountAsync(o => o.Date >= startOfWeek);
                myCoachingsWeek = await myCoachingsQuery.CountAsync(c => c.CreatedAt >= startOfWeek);

                myHazardsMonth = await myHazardsQuery.CountAsync(h => h.Tanggal >= startOfMonth);
                myInspectionsMonth = await myInspectionsQuery.CountAsync(i => i.Tanggal >= startOfMonth);
                mySafetyTalksMonth = await mySafetyTalksQuery.CountAsync(s => s.Tanggal >= startOfMonth);
                myP5msMonth = await myP5msQuery.CountAsync(p => p.Tanggal >= startOfMonth);
                myObservationsMonth = await myObservationsQuery.CountAsync(o => o.Date >= startOfMonth);
                myCoachingsMonth = await myCoachingsQuery.CountAsync(c => c.CreatedAt >= startOfMonth);
            }

            int cappedActH = Math.Min(myHazardsMonth, targetHazardReport);
            int cappedActI = Math.Min(myInspectionsMonth, targetInspeksi);
            int cappedActST = Math.Min(mySafetyTalksMonth, targetSafetyTalk);
            int cappedActO = Math.Min(myObservationsMonth, targetObservasi);
            int cappedActC = Math.Min(myCoachingsMonth, targetCoaching);

            int myTotalMonthTarget = targetHazardReport + targetInspeksi + targetSafetyTalk + targetObservasi + targetCoaching;
            int myTotalMonth = cappedActH + cappedActI + cappedActST + cappedActO + cappedActC;
            int myWeeklyTarget = myTotalMonthTarget > 0 ? Math.Max(1, (int)Math.Round(myTotalMonthTarget / 4.0, MidpointRounding.AwayFromZero)) : 0;
            int myTotalWeek = myHazardsWeek + myInspectionsWeek + mySafetyTalksWeek + myObservationsWeek + myCoachingsWeek;

            // 9. Average Closure Days for Action Plans
            var closedActions = await _context.ActionPlans
                .Where(a => !a.IsDeleted && a.Status == "Closed" && a.TanggalPerbaikan != null && (companyId == null || a.PerusahaanId == companyId.Value) && a.CreatedAt >= startOfMonth && a.CreatedAt <= endOfMonth)
                .Select(a => new { a.CreatedAt, a.TanggalPerbaikan })
                .ToListAsync();

            double avgClosureDays = 0;
            if (closedActions.Count > 0)
            {
                var totalDays = closedActions.Sum(a => ((a.TanggalPerbaikan ?? a.CreatedAt) - a.CreatedAt).TotalDays);
                avgClosureDays = Math.Round(totalDays / closedActions.Count, 1);
            }
            ViewBag.AvgClosureDays = avgClosureDays;

            ViewBag.TotalKaryawan = totalKaryawan;
            ViewBag.WeeklyTarget = weeklyTarget;
            ViewBag.WeeklyRealization = weekTotal;
            ViewBag.MonthlyTarget = monthlyTarget;
            ViewBag.MonthlyRealization = monthTotal;

            ViewBag.WeekHazards = weekHazards;
            ViewBag.WeekInspections = weekInspections;
            ViewBag.WeekSafetyTalks = weekSafetyTalks;
            ViewBag.WeekP5ms = weekP5ms;

            ViewBag.MonthHazards = monthHazards;
            ViewBag.MonthInspections = monthInspections;
            ViewBag.MonthSafetyTalks = monthSafetyTalks;
            ViewBag.MonthP5ms = monthP5ms;

            ViewBag.IncidentNearMiss = incidentNearMiss;
            ViewBag.IncidentPropertyDamage = incidentPropertyDamage;
            ViewBag.IncidentFirstAidInjury = incidentFirstAidInjury;
            ViewBag.IncidentMedicalTreatmentInjury = incidentMedicalTreatmentInjury;
            ViewBag.IncidentKebakaran = incidentKebakaran;
            ViewBag.IncidentFatality = incidentFatality;

            int accidentPyramidTotal = incidentNearMiss
                + incidentPropertyDamage
                + incidentFirstAidInjury
                + incidentMedicalTreatmentInjury
                + incidentKebakaran
                + incidentFatality;
            ViewBag.SafetyTopInsiden = accidentPyramidTotal;

            ViewBag.OpenInsiden = openInsiden;
            ViewBag.OpenKritis = openKritis;
            ViewBag.OpenExtreme = openExtreme;
            ViewBag.OpenHigh = openHigh;
            ViewBag.OpenMedium = openMedium;
            ViewBag.OpenLow = openLow;

            ViewBag.SafetyOpenExtreme = safetyOpenExtreme;
            ViewBag.SafetyOpenHigh = safetyOpenHigh;
            ViewBag.SafetyOpenMedium = safetyOpenMedium;
            ViewBag.SafetyOpenLow = safetyOpenLow;

            ViewBag.TotalOpenHazards = totalOpenHazards;
            ViewBag.TotalClosedHazards = totalClosedHazards;

            ViewBag.Leaderboard = leaderboard;
            ViewBag.MonthlyTrend = monthlyTrend;

            // 8. Monitoring Metrics ViewBags
            ViewBag.ComplianceClose = Math.Round(complianceClose, 1);
            ViewBag.OverdueRate = Math.Round(overdueRate, 1);
            ViewBag.ComplianceRisk = Math.Round(complianceRisk, 1);
            ViewBag.RRI = Math.Round(rri, 1);
            ViewBag.RHR = Math.Round(rhr, 1);
            ViewBag.RepeatHazards = repeatLocations;
            ViewBag.TotalLocations = totalLocations;
            ViewBag.TotalSignatures = totalLocations;
            ViewBag.HighRiskResolution = Math.Round(highRiskResolution, 1);

            ViewBag.UnsafeActCount = unsafeActCountMtd;
            ViewBag.UnsafeConditionCount = unsafeConditionCountMtd;
            ViewBag.UnsafeActCountYtd = unsafeActCountYtd;
            ViewBag.UnsafeConditionCountYtd = unsafeConditionCountYtd;
            ViewBag.TopAreasLabels = topAreas.Select(a => a.Area).ToList();
            ViewBag.TopAreasData = topAreas.Select(a => a.Count).ToList();

            // Individual ViewBag properties
            ViewBag.MyHazardsWeek = myHazardsWeek;
            ViewBag.MyInspectionsWeek = myInspectionsWeek;
            ViewBag.MySafetyTalksWeek = mySafetyTalksWeek;
            ViewBag.MyP5msWeek = myP5msWeek;
            ViewBag.MyObservationsWeek = myObservationsWeek;
            ViewBag.MyCoachingsWeek = myCoachingsWeek;
            ViewBag.MyTotalWeek = myTotalWeek;

            ViewBag.MyHazardsMonth = myHazardsMonth;
            ViewBag.MyInspectionsMonth = myInspectionsMonth;
            ViewBag.MySafetyTalksMonth = mySafetyTalksMonth;
            ViewBag.MyP5msMonth = myP5msMonth;
            ViewBag.MyObservationsMonth = myObservationsMonth;
            ViewBag.MyCoachingsMonth = myCoachingsMonth;
            ViewBag.MyTotalMonth = myTotalMonth;

            ViewBag.TargetHazardReport = targetHazardReport;
            ViewBag.TargetInspeksi = targetInspeksi;
            ViewBag.TargetSafetyTalk = targetSafetyTalk;
            ViewBag.TargetObservasi = targetObservasi;
            ViewBag.TargetCoaching = targetCoaching;
            ViewBag.TargetP5M = targetP5m;
            ViewBag.MyTotalMonthTarget = myTotalMonthTarget;
            ViewBag.MyWeeklyTarget = myWeeklyTarget;
            ViewBag.KategoriPengawas = kategoriPengawas;

            // Individual Gamification Rank
            string myBadgeName = "Safety Novice";
            string myBadgeIcon = "bi-shield-slash";
            string myBadgeColor = "#9ca3af";
            
            double compliancePercentage = myTotalMonthTarget > 0 ? (double)myTotalMonth / myTotalMonthTarget * 100.0 : 0.0;
            
            if (myTotalMonthTarget > 0)
            {
                if (compliancePercentage >= 100.0)
                {
                    myBadgeName = "Safety Hero (Gold)";
                    myBadgeIcon = "bi-shield-fill-check";
                    myBadgeColor = "#fbbf24";
                }
                else if (compliancePercentage >= 50.0)
                {
                    myBadgeName = "Safety Champion (Silver)";
                    myBadgeIcon = "bi-shield-fill-star";
                    myBadgeColor = "#cbd5e1";
                }
                else if (compliancePercentage >= 10.0 || myTotalMonth >= 1)
                {
                    myBadgeName = "Safety Aware (Bronze)";
                    myBadgeIcon = "bi-shield-fill";
                    myBadgeColor = "#b45309";
                }
            }
            else
            {
                if (myTotalMonth >= 5)
                {
                    myBadgeName = "Safety Hero (Gold)";
                    myBadgeIcon = "bi-shield-fill-check";
                    myBadgeColor = "#fbbf24";
                }
                else if (myTotalMonth >= 3)
                {
                    myBadgeName = "Safety Champion (Silver)";
                    myBadgeIcon = "bi-shield-fill-star";
                    myBadgeColor = "#cbd5e1";
                }
                else if (myTotalMonth >= 1)
                {
                    myBadgeName = "Safety Aware (Bronze)";
                    myBadgeIcon = "bi-shield-fill";
                    myBadgeColor = "#b45309";
                }
            }

            ViewBag.MyBadgeName = myBadgeName;
            ViewBag.MyBadgeIcon = myBadgeIcon;
            ViewBag.MyBadgeColor = myBadgeColor;

            // My Contribution Share
            double myContributionShare = monthTotal > 0 ? (double)myTotalMonth / monthTotal * 100.0 : 0.0;
            ViewBag.MyContributionShare = Math.Round(myContributionShare, 1);

            // ==================== 10. Safety Role & Monitoring Queries ====================
            ViewBag.IsSafetyRole = isSafetyRole;

            // Query active employees of this company
            var allKaryawansQuery = from k in _context.Karyawans
                                    join p in _context.Personals on k.IdPersonal equals p.IdPersonal
                                    join d in _context.Departemens on k.IdDepartemen equals d.DepartemenId into dg
                                    from d in dg.DefaultIfEmpty()
                                    join c in _context.Perusahaans on k.IdPerusahaan equals c.PerusahaanId into cg
                                    from c in cg.DefaultIfEmpty()
                                    where k.StatusAktif == true && (companyId == null || allowedCompanyIds.Contains(k.IdPerusahaan))
                                    select new
                                    {
                                        k.NoNik,
                                        p.NamaLengkap,
                                        NamaDepartemen = d != null ? d.NamaDepartemen : "General",
                                        NamaPerusahaan = c != null ? c.NamaPerusahaan : "Unknown"
                                    };
            var activeKaryawans = await allKaryawansQuery.ToListAsync();

            // Get submitters for current week
            var weekSubmitters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var weekHazNiks = await hazards.Where(h => h.Tanggal >= startOfWeek).Select(h => h.Nik).Distinct().ToListAsync();
            var weekInsNiks = await inspections.Where(i => i.Tanggal >= startOfWeek).Select(i => i.Nik).Distinct().ToListAsync();
            var weekSafNiks = await safetyTalks.Where(s => s.Tanggal >= startOfWeek).Select(s => s.Nik).Distinct().ToListAsync();
            var weekP5mNiks = await p5ms.Where(p => p.Tanggal >= startOfWeek).Select(p => p.Nik).Distinct().ToListAsync();
            
            foreach (var n in weekHazNiks.Concat(weekInsNiks).Concat(weekSafNiks).Concat(weekP5mNiks))
            {
                if (string.IsNullOrEmpty(n)) continue;
                var cleanNik = n.Trim();
                weekSubmitters[cleanNik] = weekSubmitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
            }

            var weekCoachList = await coachings.Where(c => c.CreatedAt >= startOfWeek).Select(c => new { c.Id, c.Nik }).ToListAsync();
            var weekCoachIds = weekCoachList.Select(c => c.Id).ToList();
            var weekCoachParticipants = new List<string>();
            if (weekCoachIds.Any()) 
            {
                weekCoachParticipants = await _context.CoachingParticipants.Where(p => weekCoachIds.Contains(p.CoachingId)).Select(p => p.Nik).ToListAsync();
            }

            foreach (var item in weekCoachList)
            {
                if (!string.IsNullOrEmpty(item.Nik))
                {
                    var cleanNik = item.Nik.Trim();
                    weekSubmitters[cleanNik] = weekSubmitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
                }
            }
            foreach (var pNik in weekCoachParticipants)
            {
                if (!string.IsNullOrEmpty(pNik))
                {
                    var cleanNik = pNik.Trim();
                    weekSubmitters[cleanNik] = weekSubmitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
                }
            }

            // Get submitters for current month
            var monthSubmitters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var monthHazNiks = await hazards.Where(h => h.Tanggal >= startOfMonth).Select(h => new { h.Nik }).ToListAsync();
            var monthInsNiks = await inspections.Where(i => i.Tanggal >= startOfMonth).Select(i => new { i.Nik }).ToListAsync();
            var monthSafNiks = await safetyTalks.Where(s => s.Tanggal >= startOfMonth).Select(s => new { s.Nik }).ToListAsync();
            var monthP5mNiks = await p5ms.Where(p => p.Tanggal >= startOfMonth).Select(p => new { p.Nik }).ToListAsync();

            foreach (var item in monthHazNiks.Concat(monthInsNiks).Concat(monthSafNiks).Concat(monthP5mNiks))
            {
                if (string.IsNullOrEmpty(item.Nik)) continue;
                var cleanNik = item.Nik.Trim();
                monthSubmitters[cleanNik] = monthSubmitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
            }

            var monthCoachList = await coachings.Where(c => c.CreatedAt >= startOfMonth).Select(c => new { c.Id, c.Nik }).ToListAsync();
            var monthCoachIds = monthCoachList.Select(c => c.Id).ToList();
            var monthCoachParticipants = new List<string>();
            if (monthCoachIds.Any())
            {
                monthCoachParticipants = await _context.CoachingParticipants.Where(p => monthCoachIds.Contains(p.CoachingId)).Select(p => p.Nik).ToListAsync();
            }

            foreach (var item in monthCoachList)
            {
                if (!string.IsNullOrEmpty(item.Nik))
                {
                    var cleanNik = item.Nik.Trim();
                    monthSubmitters[cleanNik] = monthSubmitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
                }
            }
            foreach (var pNik in monthCoachParticipants)
            {
                if (!string.IsNullOrEmpty(pNik))
                {
                    var cleanNik = pNik.Trim();
                    monthSubmitters[cleanNik] = monthSubmitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
                }
            }

            var uncompliantWeekList = new List<UncompliantEmployeeViewModel>();
            var uncompliantMonthList = new List<UncompliantEmployeeViewModel>();

            foreach (var k in activeKaryawans)
            {
                var cleanNik = k.NoNik.Trim();
                int monthCount = monthSubmitters.ContainsKey(cleanNik) ? monthSubmitters[cleanNik] : 0;
                int weekCount = weekSubmitters.ContainsKey(cleanNik) ? weekSubmitters[cleanNik] : 0;

                int empTotalMonthlyTarget = 4;
                if (employeeTargetsByNik.TryGetValue(cleanNik, out var et))
                {
                    empTotalMonthlyTarget = et.total;
                }

                if (empTotalMonthlyTarget > 0)
                {
                    int empWeeklyTarget = (int)Math.Round(empTotalMonthlyTarget / 4.0, MidpointRounding.AwayFromZero);
                    if (empWeeklyTarget < 1) empWeeklyTarget = 1;

                    if (weekCount < empWeeklyTarget)
                    {
                        uncompliantWeekList.Add(new UncompliantEmployeeViewModel
                        {
                            Nik = k.NoNik,
                            Nama = k.NamaLengkap,
                            Departemen = k.NamaDepartemen,
                            Perusahaan = k.NamaPerusahaan,
                            SubmissionCount = weekCount
                        });
                    }

                    if (monthCount < empTotalMonthlyTarget)
                    {
                        uncompliantMonthList.Add(new UncompliantEmployeeViewModel
                        {
                            Nik = k.NoNik,
                            Nama = k.NamaLengkap,
                            Departemen = k.NamaDepartemen,
                            Perusahaan = k.NamaPerusahaan,
                            SubmissionCount = monthCount
                        });
                    }
                }
            }

            ViewBag.UncompliantWeek = uncompliantWeekList;
            ViewBag.UncompliantMonth = uncompliantMonthList;

            // 11. Company Activity History
            var histHazards = await hazards
                .OrderByDescending(h => h.CreatedAt)
                .Take(25)
                .Select(h => new PerformanceHistoryViewModel
                {
                    Type = "Hazard",
                    Title = "Hazard: " + (h.Lokasi ?? h.Area ?? "Umum"),
                    Description = h.Temuan ?? "",
                    Date = h.CreatedAt,
                    Nik = h.Nik,
                    User = h.Nama
                }).ToListAsync();

            var histInspections = await inspections
                .OrderByDescending(i => i.CreatedAt)
                .Take(25)
                .Select(i => new PerformanceHistoryViewModel
                {
                    Type = "Inspection",
                    Title = "Inspeksi: " + (i.JenisInspeksi ?? "Umum"),
                    Description = "Area " + (i.Area ?? "umum"),
                    Date = i.CreatedAt,
                    Nik = i.Nik,
                    User = i.Nama
                }).ToListAsync();

            var histSafetyTalks = await safetyTalks
                .OrderByDescending(s => s.CreatedAt)
                .Take(25)
                .Select(s => new PerformanceHistoryViewModel
                {
                    Type = "SafetyTalk",
                    Title = "Safety Talk: " + (s.Judul ?? "Talk"),
                    Description = s.Keterangan ?? "",
                    Date = s.CreatedAt,
                    Nik = s.Nik,
                    User = s.Nama
                }).ToListAsync();

            var histP5ms = await p5ms
                .OrderByDescending(p => p.CreatedAt)
                .Take(25)
                .Select(p => new PerformanceHistoryViewModel
                {
                    Type = "P5m",
                    Title = "P5M: " + (p.Judul ?? "Pre-Start"),
                    Description = p.Keterangan ?? "",
                    Date = p.CreatedAt,
                    Nik = p.Nik,
                    User = p.Nama
                }).ToListAsync();

            var companyHistory = histHazards
                .Concat(histInspections)
                .Concat(histSafetyTalks)
                .Concat(histP5ms)
                .OrderByDescending(x => x.Date)
                .Take(50)
                .ToList();

            ViewBag.CompanyHistory = companyHistory;

            var (mapCompanyId, mapAllowedCompanyIds) = await ResolveMapCompanyScopeAsync();
            var geoSafetyData = await BuildGeoSafetyRadarDataAsync(mapCompanyId, mapAllowedCompanyIds, Request.Query["area"].FirstOrDefault()?.Trim(), true, selectedYear, selectedMonth);

            ViewBag.HazardPoints = geoSafetyData.HazardPoints;
            ViewBag.InspectionPoints = geoSafetyData.InspectionPoints;
            ViewBag.P5mPoints = geoSafetyData.P5mPoints;
            ViewBag.SafetyTalkPoints = geoSafetyData.SafetyTalkPoints;
            ViewBag.GeoAreaOptions = geoSafetyData.GeoAreaOptions;
            ViewBag.SelectedGeoArea = geoSafetyData.SelectedGeoArea;

            // Resolve logged-in user's department & rank
            if (!string.IsNullOrEmpty(userNik))
            {
                var myKaryawan = await _context.Karyawans.FirstOrDefaultAsync(k => k.NoNik == userNik && k.StatusAktif);
                if (myKaryawan != null)
                {
                    string userDeptName = "General";
                    if (myKaryawan.IdDepartemen.HasValue)
                    {
                        var dView = await _context.Departemens.FirstOrDefaultAsync(d => d.DepartemenId == myKaryawan.IdDepartemen.Value);
                        userDeptName = string.IsNullOrWhiteSpace(dView?.NamaDepartemen) ? "General" : dView.NamaDepartemen;
                    }

                    // Company Employees & Dept Calculation (include all company peers)
                    var companyEmployees = await GetEmployeesComplianceData(myKaryawan.IdPerusahaan, null, null, null, null);

                    // 1. Department rank within their company
                    var deptGroups = companyEmployees
                        .GroupBy(e => (string)e.departmentName)
                        .Select(g => new {
                            DepartmentName = g.Key,
                            MtdRate = g.Any() ? g.Average(e => (double)e.complianceRate) : 0d
                        })
                        .OrderByDescending(d => d.MtdRate)
                        .ToList();

                    var myDeptRankInfo = deptGroups
                        .Select((d, idx) => new { Dept = d, Rank = idx + 1 })
                        .FirstOrDefault(x => string.Equals(x.Dept.DepartmentName, userDeptName, StringComparison.OrdinalIgnoreCase));

                    if (myDeptRankInfo != null)
                    {
                        ViewBag.UserDeptName = userDeptName;
                        ViewBag.UserDeptMtdRate = myDeptRankInfo.Dept.MtdRate;
                        ViewBag.UserDeptRank = myDeptRankInfo.Rank;
                        ViewBag.UserDeptTotalCount = deptGroups.Count;
                        ViewBag.UserCompanyId = myKaryawan.IdPerusahaan;
                    }

                    // 2. Employee Rank
                    var myCompanyEmpRankInfo = companyEmployees
                        .Select((e, idx) => new { Emp = e, Rank = idx + 1 })
                        .FirstOrDefault(x => string.Equals((string)x.Emp.nik, userNik, StringComparison.OrdinalIgnoreCase));
                    if (myCompanyEmpRankInfo != null)
                    {
                        ViewBag.UserEmpCompanyRank = myCompanyEmpRankInfo.Rank;
                        ViewBag.UserEmpCompanyTotalCount = companyEmployees.Count;
                    }

                    var deptEmployees = companyEmployees.Where(e => string.Equals((string)e.departmentName, userDeptName, StringComparison.OrdinalIgnoreCase)).ToList();
                    var myDeptEmpRankInfo = deptEmployees
                        .Select((e, idx) => new { Emp = e, Rank = idx + 1 })
                        .FirstOrDefault(x => string.Equals((string)x.Emp.nik, userNik, StringComparison.OrdinalIgnoreCase));
                    if (myDeptEmpRankInfo != null)
                    {
                        ViewBag.UserEmpDeptRank = myDeptEmpRankInfo.Rank;
                        ViewBag.UserEmpDeptTotalCount = deptEmployees.Count;
                    }
                }
            }

            var viewDataCache = new Dictionary<string, object?>();
            foreach (var kvp in ViewData)
            {
                viewDataCache[kvp.Key] = kvp.Value;
            }
            cache.Set(cacheKey, viewDataCache, TimeSpan.FromMinutes(5));

            return View();
        }

        [HttpGet]
        public async Task<IActionResult> League(int? companyId = null, string mode = "dept", int? year = null, int? month = null, string targetFilter = "target", int? parentId = null, bool showAllPlayers = false, string squadTab = "best", string? departmentName = null)
        {
            ViewData["HeaderTitle"] = "League SAP";
            ViewData["ActiveTab"] = "Performance";
            ViewBag.Mode = mode; // "dept" or "company"
            ViewBag.TargetFilter = targetFilter;
            ViewBag.ParentId = parentId;
            ViewBag.ShowAllPlayers = showAllPlayers;
            ViewBag.SquadTab = string.Equals(squadTab, "volume", StringComparison.OrdinalIgnoreCase) ? "volume" : "best";
            ViewBag.DepartmentName = departmentName;

            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;
            ViewBag.SelectedYear = selectedYear;
            ViewBag.SelectedMonth = selectedMonth;

            var (resolvedCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var userNik = User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
                          ?? User.FindFirst("Nrp")?.Value 
                          ?? User.Identity?.Name;
            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isOwnerRole = string.Equals(roleClaim, "Owner", StringComparison.OrdinalIgnoreCase);
            var userCompanyStr = User.FindFirst("CompanyId")?.Value;
            int? loggedInUserCompanyId = int.TryParse(userCompanyStr, out int parsedCid) && parsedCid > 0 ? parsedCid : resolvedCompanyId;
            var isTopCompany = loggedInUserCompanyId.HasValue && loggedInUserCompanyId.Value == 1;
            var isAdmin = User.IsInRole("Admin") 
                          || User.IsInRole("Administrator") 
                          || string.Equals(roleClaim, "Admin", StringComparison.OrdinalIgnoreCase) 
                          || string.Equals(roleClaim, "Administrator", StringComparison.OrdinalIgnoreCase) 
                          || string.Equals(userNik, "24051940986", StringComparison.OrdinalIgnoreCase);
            bool isTopParent = isAdmin || isOwnerRole || isTopCompany;

            var jobTitle = User.FindFirst("JobTitle")?.Value;
            var department = User.FindFirst("Department")?.Value;
            bool isSafetyRole = CheckIsSafetyRole(jobTitle, department, isAdmin);
            ViewBag.IsSafetyRole = isSafetyRole;
            ViewBag.IsAdmin = isAdmin;
            ViewBag.IsTopParent = isTopParent;

            if (!isAdmin && (targetFilter == "nontarget_pengawas" || targetFilter == "nonstaff_targeted"))
            {
                targetFilter = "target";
                ViewBag.TargetFilter = "target";
            }

            // Fetch all active companies
            var allCompanies = await _context.Perusahaans
                .Where(p => p.StatusAktif)
                .OrderBy(p => p.NamaPerusahaan)
                .ToListAsync();

            List<PerusahaanView> allowedCompanies;
            if (isTopParent)
            {
                allowedCompanies = allCompanies.Where(p => !ExcludedCompanies.IsExcluded(p.PerusahaanId)).ToList();
            }
            else
            {
                allowedCompanies = allCompanies
                    .Where(p => allowedCompanyIds.Contains(p.PerusahaanId) && !ExcludedCompanies.IsExcluded(p.PerusahaanId))
                    .ToList();
            }

            if (allowedCompanies == null || !allowedCompanies.Any())
            {
                return RedirectToAction("Index", "Home");
            }

            int defaultCompanyId = 0;
            if (isTopParent)
            {
                defaultCompanyId = 1; // Default ke PT INDEXIM COALINDO untuk Top Parent
            }
            else
            {
                defaultCompanyId = loggedInUserCompanyId ?? (allowedCompanies.Any() ? allowedCompanies.First().PerusahaanId : 1);
            }

            int selectedCompanyId = companyId ?? defaultCompanyId;
            
            // Security check: Non-top parent cannot inspect outside their allowed scope
            if (!isTopParent && !allowedCompanyIds.Contains(selectedCompanyId))
            {
                selectedCompanyId = defaultCompanyId;
            }

            var selectedCompany = allCompanies.FirstOrDefault(c => c.PerusahaanId == selectedCompanyId) ?? allowedCompanies.First();

            int? effectiveParentScope = null;
            userNik ??= User.Identity?.Name ?? User.FindFirst("Nrp")?.Value;

            if (!isTopParent)
            {
                if (loggedInUserCompanyId.HasValue && selectedCompanyId != loggedInUserCompanyId.Value)
                {
                    effectiveParentScope = loggedInUserCompanyId.Value;
                }
                else
                {
                    // User viewing their own company (e.g. Hexindo viewing Hexindo):
                    // Harus tetap bisa melihat seluruh sesama rekan karyawannya (tidak disekat per node/parent)
                    effectiveParentScope = null;
                }
            }
            else
            {
                if (parentId.HasValue && parentId.Value > 0)
                {
                    effectiveParentScope = parentId.Value;
                }
            }

            // Hierarchy scoping:
            // 1. Parent tertinggi (Admin, Owner, Indexim) melihat seluruh perusahaan yang bertanding di Liga (semua childs).
            // 2. Intermediate parent (Maincon KPP/UDU/MGE) melihat dirinya sendiri dan seluruh anak perusahaannya (childs / subcon).
            // 3. Child / subcon hanya melihat dirinya sendiri.
            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();
            HashSet<int> targetCompanyIds;
            if (isTopParent)
            {
                targetCompanyIds = allCompanies.Select(c => c.PerusahaanId).ToHashSet();
            }
            else
            {
                int scopeRootId = loggedInUserCompanyId ?? selectedCompany.PerusahaanId;
                targetCompanyIds = BuildCompanyHierarchyScope(scopeRootId, allCompanies, relations);
            }

            bool isUserParent = isTopParent || (loggedInUserCompanyId.HasValue && CheckIsCompanyParent(loggedInUserCompanyId.Value, allCompanies, relations));
            bool isSelectedCompanyParent = CheckIsCompanyParent(selectedCompany.PerusahaanId, allCompanies, relations);

            ViewBag.Companies = allowedCompanies;
            ViewBag.SelectedCompanyId = selectedCompany.PerusahaanId;
            ViewBag.CompanyName = selectedCompany.NamaPerusahaan;
            ViewBag.HasChildCompanies = isTopParent || isUserParent || isSelectedCompanyParent || targetCompanyIds.Count > 1;
            ViewBag.IsTopParent = isTopParent;

            if (!isTopParent && !isUserParent && (mode == "company" || mode == "core"))
            {
                mode = "dept";
                ViewBag.Mode = "dept";
            }

            if (string.Equals(mode, "awards", StringComparison.OrdinalIgnoreCase) && !isAdmin)
            {
                mode = "dept";
                ViewBag.Mode = "dept";
            }

            if (string.Equals(mode, "awards", StringComparison.OrdinalIgnoreCase) && isAdmin)
            {
                ViewBag.AwardsData = await BuildLeagueAwardsDataAsync(
                    selectedYear, selectedMonth, allCompanies, allowedCompanies, relations);
                return View();
            }

            var qualitySummary = await _qualityService.GetMonthlyQualityStatsAsync(selectedYear, selectedMonth);
            var nikQualityStats = qualitySummary.NikStats;
            var deptQualityStats = qualitySummary.DeptStats;
            var compQualityStats = qualitySummary.CompStats;

            if (mode == "company" || mode == "core")
            {
                // Liga Antar Company: Compare selected company, peer parents, and all its child companies (subcons)
                // Child company will only compare within its own scope (never sees parent)
                // Parent company will show itself, peer parents, AND all of its child companies
                var companyStandings = new List<dynamic>();
                var allEmployees = new List<dynamic>();

                var companiesToCompare = allowedCompanies
                    .Where(c => targetCompanyIds.Contains(c.PerusahaanId) && !ExcludedCompanies.IsExcluded(c.PerusahaanId))
                    .ToList();

                if (mode == "core")
                {
                    companiesToCompare = companiesToCompare.Where(c => CoreCompanyNames.Contains(c.NamaPerusahaan ?? "")).ToList();
                }

                bool includeNonTarget = !string.Equals(targetFilter, "target", StringComparison.OrdinalIgnoreCase);

                var monthlyActionPlans = await GetMonthlyActionPlansAsync(selectedYear, selectedMonth);

                var startOfMonthM = new DateTime(selectedYear, selectedMonth, 1);
                var endOfMonthM = startOfMonthM.AddMonths(1).AddTicks(-1);

                var allHazardsMonth = (await _context.HazardReports
                    .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && h.Tanggal >= startOfMonthM && h.Tanggal <= endOfMonthM && h.Nik != null)
                    .Select(h => new { h.PerusahaanId, Nik = h.Nik.Trim(), h.Tanggal, h.Waktu, h.Lokasi, h.StatusTemuan, Temuan = h.Temuan.Substring(0, 100) })
                    .Distinct()
                    .ToListAsync())
                    .Select(h => new { h.PerusahaanId, h.Nik, h.StatusTemuan })
                    .ToList();

                var hazardCounts = allHazardsMonth.GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
                var closedHazardCounts = allHazardsMonth.Where(h => IsClosedStatus(h.StatusTemuan)).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());

                foreach (var comp in companiesToCompare)
                {
                    int? compParentScope = (mode == "company" || mode == "core")
                        ? null
                        : ((selectedCompanyId > 0 && selectedCompanyId != comp.PerusahaanId) ? selectedCompanyId : effectiveParentScope);

                    var compEmps = await GetEmployeesComplianceData(comp.PerusahaanId, null, selectedYear, selectedMonth, compParentScope, includeNonTarget: includeNonTarget);

                    allEmployees.AddRange(compEmps);

                    var targetEmps = compEmps.Where(e => (bool)e.isTargetSap).ToList();

                    int totalTarget = targetEmps.Sum(e => (int)e.mtdTotalTarget);
                    int totalActual = targetEmps.Sum(e => (int)e.mtdTotalActual);

                    int hAct = targetEmps.Sum(e => Math.Min((int)e.hazard.actual, (int)e.hazard.target));
                    int hTgt = targetEmps.Sum(e => (int)e.hazard.target);

                    int iAct = targetEmps.Sum(e => Math.Min((int)e.inspeksi.actual, (int)e.inspeksi.target));
                    int iTgt = targetEmps.Sum(e => (int)e.inspeksi.target);

                    int stAct = targetEmps.Sum(e => Math.Min((int)e.safetyTalk.actual, (int)e.safetyTalk.target));
                    int stTgt = targetEmps.Sum(e => (int)e.safetyTalk.target);

                    int oAct = targetEmps.Sum(e => Math.Min((int)e.observasi.actual, (int)e.observasi.target));
                    int oTgt = targetEmps.Sum(e => (int)e.observasi.target);

                    int cAct = targetEmps.Sum(e => Math.Min((int)e.coaching.actual, (int)e.coaching.target));
                    int cTgt = targetEmps.Sum(e => (int)e.coaching.target);

                    int p5mAct = targetEmps.Sum(e => Math.Min((int)e.p5m.actual, (int)e.p5m.target));
                    int p5mTgt = targetEmps.Sum(e => (int)e.p5m.target);

                    var compAssignedAp = monthlyActionPlans.Where(a => a.PerusahaanId == comp.PerusahaanId).ToList();
                    int compApTotal = compAssignedAp.Count;
                    int compApClosed = compAssignedAp.Count(a => IsClosedStatus(a.Status));

                    int hC = hazardCounts.TryGetValue(comp.PerusahaanId, out int hcVal) ? hcVal : 0;
                    int hCClosed = closedHazardCounts.TryGetValue(comp.PerusahaanId, out int hccVal) ? hccVal : 0;

                    // Close rate adalah beban pembuat SAP (berdasarkan Hazard & Action Plan yang dibuat perusahaan), persis sesuai di Compliance
                    int compEffectiveTotalAp = compApTotal >= hC && compApTotal > 0 ? compApTotal : hC;
                    int compEffectiveClosedAp = compApTotal >= hC && compApTotal > 0 ? compApClosed : hCClosed;
                    double compCloseRate = compEffectiveTotalAp > 0 ? Math.Round(Math.Min(100.0, (double)compEffectiveClosedAp / compEffectiveTotalAp * 100.0), 1) : 100.0;

                    double mtdRate = totalTarget > 0 ? Math.Min(100.0, Math.Round((double)totalActual / totalTarget * 100.0, 1)) : 0;
                    double hRate = hTgt > 0 ? Math.Min(100.0, Math.Round((double)hAct / hTgt * 100.0, 1)) : -1;
                    double iRate = iTgt > 0 ? Math.Min(100.0, Math.Round((double)iAct / iTgt * 100.0, 1)) : -1;
                    double stRate = stTgt > 0 ? Math.Min(100.0, Math.Round((double)stAct / stTgt * 100.0, 1)) : -1;
                    double oRate = oTgt > 0 ? Math.Min(100.0, Math.Round((double)oAct / oTgt * 100.0, 1)) : -1;
                    double cRate = cTgt > 0 ? Math.Min(100.0, Math.Round((double)cAct / cTgt * 100.0, 1)) : -1;
                    double p5mRate = p5mTgt > 0 ? Math.Min(100.0, Math.Round((double)p5mAct / p5mTgt * 100.0, 1)) : -1;

                    companyStandings.Add(new {
                        CompanyId = comp.PerusahaanId,
                        CompanyName = comp.NamaPerusahaan,
                        PjoName = comp.NamaPjo,
                        EmployeeCount = targetEmps.Count,
                        TotalTarget = totalTarget,
                        TotalActual = totalActual,
                        MtdAchievementRate = mtdRate,
                        MtdHazardRate = hRate,
                        MtdInspeksiRate = iRate,
                        MtdSafetyTalkRate = stRate,
                        MtdObservasiRate = oRate,
                        MtdCoachingRate = cRate,
                        MtdP5mRate = p5mRate,
                        MtdCloseRate = compCloseRate,
                        HazardActual = hAct, HazardTarget = hTgt,
                        InspeksiActual = iAct, InspeksiTarget = iTgt,
                        SafetyTalkActual = stAct, SafetyTalkTarget = stTgt,
                        ObservasiActual = oAct, ObservasiTarget = oTgt,
                        CoachingActual = cAct, CoachingTarget = cTgt,
                        P5mActual = p5mAct, P5mTarget = p5mTgt,
                        ApTotal = compEffectiveTotalAp,
                        ApClosed = compEffectiveClosedAp,
                        TotalScore = 0.0
                    });
                }

                int maxTargetAll = companyStandings.Any() ? companyStandings.Max(x => (int)x.TotalTarget) : 1;
                if (maxTargetAll <= 0) maxTargetAll = 1;

                int maxTargetTier1 = companyStandings.Where(x => (int)x.EmployeeCount > 100).Select(x => (int)x.TotalTarget).DefaultIfEmpty(1).Max();
                int maxTargetTier2 = companyStandings.Where(x => (int)x.EmployeeCount >= 21 && (int)x.EmployeeCount <= 100).Select(x => (int)x.TotalTarget).DefaultIfEmpty(1).Max();
                int maxTargetTier3 = companyStandings.Where(x => (int)x.EmployeeCount <= 20).Select(x => (int)x.TotalTarget).DefaultIfEmpty(1).Max();

                if (maxTargetTier1 <= 0) maxTargetTier1 = 1;
                if (maxTargetTier2 <= 0) maxTargetTier2 = 1;
                if (maxTargetTier3 <= 0) maxTargetTier3 = 1;

                bool isCurrentNewPolicy = (selectedYear > 2026) || (selectedYear == 2026 && selectedMonth >= 9);
                ViewBag.IsNewPolicyPeriod = isCurrentNewPolicy;

                var rankedStandings = new List<dynamic>();
                foreach (var x in companyStandings)
                {
                    int empCount = (int)x.EmployeeCount;
                    int effectiveMaxTarget = (mode == "company")
                        ? (empCount > 100 ? maxTargetTier1 : (empCount >= 21 ? maxTargetTier2 : maxTargetTier3))
                        : maxTargetAll;
                    string tierLabel = (mode == "company")
                        ? (empCount > 100 ? "Tier 1 (>100 Skuad)" : (empCount >= 21 ? "Tier 2 (21-100 Skuad)" : "Tier 3 (1-20 Skuad)"))
                        : "Perusahaan Inti";

                    double scorePencapaian = Math.Min(100.0, Math.Max(0.0, (double)x.MtdAchievementRate));
                    double scoreSkalaBeban = (effectiveMaxTarget > 0 && (int)x.TotalTarget > 0)
                        ? ((int)x.TotalTarget >= effectiveMaxTarget ? 100.0 : Math.Min(100.0, Math.Max(0.0, (Math.Log10((int)x.TotalTarget + 1) / Math.Log10(effectiveMaxTarget + 1)) * 100.0)))
                        : 0.0;
                    double scoreCloseRate = (double)x.MtdCloseRate;
                    int cIdStanding = (int)x.CompanyId;
                    double scoreKualitas = (compQualityStats.TryGetValue(cIdStanding, out var cQ) && cQ.TotalRated > 0)
                        ? cQ.ScoreKualitas
                        : ((int)x.TotalActual > 0 ? 100.0 : 0.0);

                    double wClose = isCurrentNewPolicy ? 0.30 : 0.40;
                    double wKualitas = 0.25;
                    double wCapaian = isCurrentNewPolicy ? 0.35 : 0.20;
                    double wBeban = isCurrentNewPolicy ? 0.10 : 0.15;

                    double ptsClose = Math.Round(scoreCloseRate * wClose, 2);
                    double ptsKualitas = Math.Round(scoreKualitas * wKualitas, 2);
                    double ptsPencapaian = Math.Round(scorePencapaian * wCapaian, 2);
                    double ptsBeban = Math.Round(scoreSkalaBeban * wBeban, 2);

                    double totalScore = ptsClose + ptsKualitas + ptsPencapaian + ptsBeban;

                    rankedStandings.Add(new {
                        CompanyId = x.CompanyId,
                        CompanyName = x.CompanyName,
                        PjoName = x.PjoName,
                        EmployeeCount = x.EmployeeCount,
                        TotalTarget = x.TotalTarget,
                        TotalActual = x.TotalActual,
                        MtdAchievementRate = x.MtdAchievementRate,
                        MtdHazardRate = x.MtdHazardRate,
                        MtdInspeksiRate = x.MtdInspeksiRate,
                        MtdSafetyTalkRate = x.MtdSafetyTalkRate,
                        MtdObservasiRate = x.MtdObservasiRate,
                        MtdCoachingRate = x.MtdCoachingRate,
                        MtdP5mRate = x.MtdP5mRate,
                        MtdCloseRate = x.MtdCloseRate,
                        ScoreCloseRate = Math.Round(scoreCloseRate, 1),
                        ScoreKualitas = Math.Round(scoreKualitas, 1),
                        ScorePencapaian = Math.Round(scorePencapaian, 1),
                        ScoreCapaian = Math.Round(scorePencapaian, 1),
                        ScoreSkalaBeban = Math.Round(scoreSkalaBeban, 1),
                        PtsClose = ptsClose,
                        PtsKualitas = ptsKualitas,
                        PtsPencapaian = ptsPencapaian,
                        PtsCapaian = ptsPencapaian,
                        PtsBeban = ptsBeban,
                        WeightClose = (int)(wClose * 100),
                        WeightKualitas = (int)(wKualitas * 100),
                        WeightCapaian = (int)(wCapaian * 100),
                        WeightBeban = (int)(wBeban * 100),
                        TotalScore = Math.Round(totalScore, 2),
                        MaxTargetAll = maxTargetAll,
                        MaxTargetDept = effectiveMaxTarget,
                        MaxTargetTier = effectiveMaxTarget,
                        TierLabel = tierLabel,
                        HazardActual = x.HazardActual, HazardTarget = x.HazardTarget,
                        InspeksiActual = x.InspeksiActual, InspeksiTarget = x.InspeksiTarget,
                        SafetyTalkActual = x.SafetyTalkActual, SafetyTalkTarget = x.SafetyTalkTarget,
                        ObservasiActual = x.ObservasiActual, ObservasiTarget = x.ObservasiTarget,
                        CoachingActual = x.CoachingActual, CoachingTarget = x.CoachingTarget,
                        P5mActual = x.P5mActual, P5mTarget = x.P5mTarget,
                        ApTotal = x.ApTotal,
                        ApClosed = x.ApClosed
                    });
                }

                // Urutan klasemen diselaraskan dengan Compliance: TotalScore DESC, lalu MtdCloseRate DESC, lalu MtdAchievementRate DESC
                var allStandings = rankedStandings.Where(x => (int)x.TotalTarget > 0).OrderByDescending(x => (double)x.TotalScore).ThenByDescending(x => (double)x.MtdCloseRate).ThenByDescending(x => (double)x.MtdAchievementRate).ToList();
                ViewBag.CompanyStandings = allStandings.Where(x => !((int)x.TotalTarget > 0 && (double)x.MtdAchievementRate == 0)).ToList();
                ViewBag.CompanyRedZone = allStandings.Where(x => (int)x.TotalTarget > 0 && (double)x.MtdAchievementRate == 0).ToList();

                // 3 Klasemen menurut jumlah karyawan (Skuad SAP):
                // Tier 1: Skuad > 100
                // Tier 2: Skuad 21 - 100
                // Tier 3: Skuad 1 - 20
                var tier1All = allStandings.Where(x => (int)x.EmployeeCount > 100).ToList();
                ViewBag.Tier1Standings = tier1All.Where(x => (double)x.MtdAchievementRate > 0).ToList();
                ViewBag.Tier1RedZone = tier1All.Where(x => (double)x.MtdAchievementRate == 0).ToList();

                var tier2All = allStandings.Where(x => (int)x.EmployeeCount >= 21 && (int)x.EmployeeCount <= 100).ToList();
                ViewBag.Tier2Standings = tier2All.Where(x => (double)x.MtdAchievementRate > 0).ToList();
                ViewBag.Tier2RedZone = tier2All.Where(x => (double)x.MtdAchievementRate == 0).ToList();

                var tier3All = allStandings.Where(x => (int)x.EmployeeCount <= 20).ToList();
                ViewBag.Tier3Standings = tier3All.Where(x => (double)x.MtdAchievementRate > 0).ToList();
                ViewBag.Tier3RedZone = tier3All.Where(x => (double)x.MtdAchievementRate == 0).ToList();

                // Non-admin can only see their own squad players even in global league mode
                var scopedEmployees = allEmployees
                    .Where(e => isAdmin || (isSafetyRole && allowedCompanyIds.Contains((int)e.companyId)) || (int)e.companyId == resolvedCompanyId);

                IEnumerable<dynamic> filteredEmployees;
                if (string.Equals(targetFilter, "nontarget_active", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = scopedEmployees.Where(e => (bool)e.isNonTarget && (bool)e.isActivelyReporting);
                }
                else if (string.Equals(targetFilter, "nontarget", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = scopedEmployees.Where(e => (bool)e.isNonTarget);
                }
                else if (string.Equals(targetFilter, "all", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = scopedEmployees;
                }
                else // default "target"
                {
                    filteredEmployees = scopedEmployees.Where(e => (bool)e.isTargetSap);
                }

                // Skala Beban Skuad Pemain:
                // Di Super League (mode == "company") atau Perusahaan Inti (mode == "core"),
                // tolak ukur beban operasional (max target) dibandingkan terhadap seluruh karyawan yang bertanding di liga tersebut,
                // sehingga adil bagi pengawas operasional berbeban tinggi (tidak tersalip staf ber-target kecil).
                int maxTargetPlayerLeague = filteredEmployees
                    .Where(e => (bool)e.isTargetSap)
                    .Select(e => (int)e.mtdTotalTarget)
                    .DefaultIfEmpty(1)
                    .Max();
                if (maxTargetPlayerLeague <= 0) maxTargetPlayerLeague = 1;

                var compNameLookup = allCompanies.ToDictionary(c => c.PerusahaanId, c => c.NamaPerusahaan ?? "");

                var sortedEmployees = filteredEmployees
                    .Select(e => {
                        int empTarget = (int)e.mtdTotalTarget;
                        int empActual = (int)e.mtdTotalActual;
                        string dept = (string)e.departmentName ?? "";

                        int empCompId = 0;
                        try { empCompId = (int)(e.companyId ?? 0); } catch { }
                        string empCompName = "";
                        if (empCompId > 0 && compNameLookup.TryGetValue(empCompId, out var foundCompName))
                        {
                            empCompName = foundCompName;
                        }
                        else
                        {
                            empCompName = selectedCompany.NamaPerusahaan ?? "";
                        }

                        double closeRate = (double)e.closeRate;
                        double complianceRate = (double)e.complianceRate;
                        string eNik = ((string)e.nik ?? "").Trim();
                        double scoreCloseRate = Math.Min(100.0, Math.Max(0.0, closeRate));
                        double scoreKualitas = (nikQualityStats.TryGetValue(eNik, out var empQ) && empQ.TotalRated > 0)
                            ? empQ.ScoreKualitas
                            : (empActual > 0 ? 100.0 : 0.0);
                        double scoreCapaian = Math.Min(100.0, Math.Max(0.0, complianceRate));
                        double scoreSkalaBeban = (empTarget > 0 && maxTargetPlayerLeague > 0)
                            ? Math.Min(100.0, Math.Max(0.0, ((double)empTarget / maxTargetPlayerLeague) * 100.0))
                            : ((bool)e.isActivelyReporting ? 100.0 : 0.0);

                        double ptsClose = Math.Round(scoreCloseRate * 0.30, 2);
                        double ptsKualitas = Math.Round(scoreKualitas * 0.25, 2);
                        double ptsCapaian = Math.Round(scoreCapaian * 0.35, 2);
                        double ptsBeban = Math.Round(scoreSkalaBeban * 0.10, 2);
                        double totalScore = Math.Round(ptsClose + ptsKualitas + ptsCapaian + ptsBeban, 2);

                        return new {
                            name = (string)e.karyawanName,
                            nik = (string)e.nik,
                            companyId = empCompId,
                            companyName = empCompName,
                            departmentName = (string)e.departmentName,
                            jabatanName = (string)e.jabatanName,
                            namaJabatanExisting = (string?)e.namaJabatanExisting,
                            namaJabatanStandar = (string?)e.namaJabatanStandar,
                            kategoriPengawas = (string?)e.kategoriPengawas,
                            kategoriMapping = (string?)e.kategoriMapping,
                            alasanTargetZero = (string?)e.alasanTargetZero,
                            isPotentialSupervisorNonSap = (bool)(e.isPotentialSupervisorNonSap ?? false),
                            isNonStaffTargetedSap = (bool)(e.isNonStaffTargetedSap ?? false),
                            isTargetSap = (bool)e.isTargetSap,
                            isNonTarget = (bool)e.isNonTarget,
                            isActivelyReporting = (bool)e.isActivelyReporting,
                            totalActualAll = (int)e.totalActualAll,
                            complianceRate = complianceRate,
                            closeRate = closeRate,
                            crCreatorScore = (double)(e.crCreatorScore ?? 100.0),
                            crPicScore = (double)(e.crPicScore ?? 100.0),
                            crCreatedTotal = (int)(e.crCreatedTotal ?? 0),
                            crCreatedClosedFull = (int)(e.crCreatedClosedFull ?? 0),
                            crCreatedClosedSelf = (int)(e.crCreatedClosedSelf ?? 0),
                            crCreatedOpen = (int)(e.crCreatedOpen ?? 0),
                            crAssignedTotal = (int)(e.crAssignedTotal ?? 0),
                            crAssignedClosed = (int)(e.crAssignedClosed ?? 0),
                            scoreCloseRate = Math.Round(scoreCloseRate, 1),
                            scoreKualitas = Math.Round(scoreKualitas, 1),
                            scoreCapaian = Math.Round(scoreCapaian, 1),
                            scoreSkalaBeban = Math.Round(scoreSkalaBeban, 1),
                            ptsClose = ptsClose,
                            ptsKualitas = ptsKualitas,
                            ptsCapaian = ptsCapaian,
                            ptsBeban = ptsBeban,
                            totalScore = totalScore,
                            maxTargetPlayer = maxTargetPlayerLeague,
                            mtdTotalTarget = empTarget,
                            mtdTotalActual = empActual,
                            onsiteDays = (int)e.onsiteDays,
                            hasRoster = (bool)e.hasRoster,
                            isOneSync = (bool)(e.isOneSync ?? false),
                            isNewHire = (bool)(e.isNewHire ?? false),
                            tanggalMasukStr = (string?)e.tanggalMasukStr,
                            targetCompletionTime = (DateTime?)e.targetCompletionTime,
                            lastReportTime = (DateTime?)e.lastReportTime,
                            completionOrLastReportTime = (DateTime?)e.completionOrLastReportTime,
                            completionTimeStr = (string?)e.completionTimeStr,
                            isTargetCompleted = (bool)(e.isTargetCompleted ?? false),
                            hazard = new { actual = (int)e.hazard.actual, target = (int)e.hazard.target },
                            inspeksi = new { actual = (int)e.inspeksi.actual, target = (int)e.inspeksi.target },
                            safetyTalk = new { actual = (int)e.safetyTalk.actual, target = (int)e.safetyTalk.target },
                            observasi = new { actual = (int)e.observasi.actual, target = (int)e.observasi.target },
                            coaching = new { actual = (int)e.coaching.actual, target = (int)e.coaching.target },
                            p5m = new { actual = (int)e.p5m.actual, target = (int)e.p5m.target }
                        };
                    })
                    .OrderBy(e => (e.mtdTotalTarget == 0 && !e.isActivelyReporting) ? 1 : 0)
                    .ThenByDescending(e => (double)e.totalScore) // Penempatan ranking perkaryawan mengacu pada Skor PTS (konsisten dengan Klasemen Perusahaan & Departemen)
                    .ThenByDescending(e => (double)e.complianceRate)
                    .ThenByDescending(e => (double)e.closeRate)
                    .ThenBy(e => (DateTime)(e.completionOrLastReportTime ?? DateTime.MaxValue)) // Jika nilai sama: ambil yang tercepat tuntas/lapor di bulan berjalan
                    .ThenByDescending(e => (int)e.totalActualAll) // Nilai tambah: keaktifan terus membuat laporan safety riil saat PTS & waktu sama
                    .ThenByDescending(e => (int)(e.hazard.actual + e.inspeksi.actual + e.safetyTalk.actual + e.observasi.actual + e.coaching.actual + e.p5m.actual))
                    .ToList();
                var sortedByVolume = sortedEmployees
                    .OrderBy(e => (e.mtdTotalTarget == 0 && !e.isActivelyReporting) ? 1 : 0)
                    .ThenByDescending(e => (int)e.totalActualAll)
                    .ThenByDescending(e => (double)e.totalScore)
                    .ThenByDescending(e => (double)e.complianceRate)
                    .ToList();

                ViewBag.TotalPlayerCount = sortedEmployees.Count;
                if (!showAllPlayers)
                {
                    ViewBag.Employees = sortedEmployees.Take(10).ToList();
                    ViewBag.TopReporters = sortedByVolume.Take(10).ToList();
                }
                else
                {
                    ViewBag.Employees = sortedEmployees;
                    ViewBag.TopReporters = sortedByVolume;
                }
            }
            else
            {
                // Liga Internal: Departments
                // Always fetch all employees so we can detect non-SAP supervisors and total active staff accurately
                var employees = await GetEmployeesComplianceData(selectedCompany.PerusahaanId, null, selectedYear, selectedMonth, effectiveParentScope, includeNonTarget: true);
                var targetEmployees = employees.Where(e => (bool)e.isTargetSap).ToList();

                var nonSapSupervisors = employees.Where(e => (bool)e.isPotentialSupervisorNonSap).ToList();
                var nonStaffTargeted = employees.Where(e => (bool)e.isNonStaffTargetedSap).ToList();
                if (isAdmin)
                {
                    ViewBag.NonSapSupervisorsCount = nonSapSupervisors.Count;
                    ViewBag.NonSapSupervisors = nonSapSupervisors;
                    ViewBag.NonStaffTargetedCount = nonStaffTargeted.Count;
                    ViewBag.NonStaffTargeted = nonStaffTargeted;
                }
                else
                {
                    ViewBag.NonSapSupervisorsCount = 0;
                    ViewBag.NonSapSupervisors = new List<dynamic>();
                    ViewBag.NonStaffTargetedCount = 0;
                    ViewBag.NonStaffTargeted = new List<dynamic>();
                }
                ViewBag.TargetSapCount = targetEmployees.Count;
                ViewBag.TotalActiveEmployees = employees.Count;

                var monthlyActionPlans = await GetMonthlyActionPlansAsync(selectedYear, selectedMonth);

                var rawDeptList = targetEmployees
                    .GroupBy(e => (string)e.departmentName)
                    .Select(g => {
                        int employeeCount = g.Count();
                        
                        int totalTarget = g.Sum(e => (int)e.mtdTotalTarget);
                        int totalActual = g.Sum(e => (int)e.mtdTotalActual);
                        
                        int hAct = g.Sum(e => Math.Min((int)e.hazard.actual, (int)e.hazard.target));
                        int hTgt = g.Sum(e => (int)e.hazard.target);
                        
                        int iAct = g.Sum(e => Math.Min((int)e.inspeksi.actual, (int)e.inspeksi.target));
                        int iTgt = g.Sum(e => (int)e.inspeksi.target);
                        
                        int stAct = g.Sum(e => Math.Min((int)e.safetyTalk.actual, (int)e.safetyTalk.target));
                        int stTgt = g.Sum(e => (int)e.safetyTalk.target);
                        
                        int oAct = g.Sum(e => Math.Min((int)e.observasi.actual, (int)e.observasi.target));
                        int oTgt = g.Sum(e => (int)e.observasi.target);
                        
                        int cAct = g.Sum(e => Math.Min((int)e.coaching.actual, (int)e.coaching.target));
                        int cTgt = g.Sum(e => (int)e.coaching.target);
                        
                        int p5mAct = g.Sum(e => Math.Min((int)e.p5m.actual, (int)e.p5m.target));
                        int p5mTgt = g.Sum(e => (int)e.p5m.target);

                        var deptName = g.Key;
                        var deptAssignedAp = monthlyActionPlans.Where(a =>
                            a.PerusahaanId == selectedCompany.PerusahaanId &&
                            ((!string.IsNullOrEmpty(a.DepartemenPja) && string.Equals(a.DepartemenPja.Trim(), deptName.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                             (!string.IsNullOrEmpty(a.DepartemenPic) && string.Equals(a.DepartemenPic.Trim(), deptName.Trim(), StringComparison.OrdinalIgnoreCase)))
                        ).ToList();

                        int deptEffectiveTotalAp = deptAssignedAp.Count;
                        int deptEffectiveClosedAp = deptAssignedAp.Count(a => IsClosedStatus(a.Status));
                        double deptCloseRate = deptEffectiveTotalAp > 0 ? Math.Round(Math.Min(100.0, (double)deptEffectiveClosedAp / deptEffectiveTotalAp * 100.0), 1) : 100.0;
                        
                        double mtdRate = totalTarget > 0 ? Math.Min(100.0, Math.Round((double)totalActual / totalTarget * 100.0, 1)) : 0;
                        double hRate = hTgt > 0 ? Math.Min(100.0, Math.Round((double)hAct / hTgt * 100.0, 1)) : -1;
                        double iRate = iTgt > 0 ? Math.Min(100.0, Math.Round((double)iAct / iTgt * 100.0, 1)) : -1;
                        double stRate = stTgt > 0 ? Math.Min(100.0, Math.Round((double)stAct / stTgt * 100.0, 1)) : -1;
                        double oRate = oTgt > 0 ? Math.Min(100.0, Math.Round((double)oAct / oTgt * 100.0, 1)) : -1;
                        double cRate = cTgt > 0 ? Math.Min(100.0, Math.Round((double)cAct / cTgt * 100.0, 1)) : -1;
                        double p5mRate = p5mTgt > 0 ? Math.Min(100.0, Math.Round((double)p5mAct / p5mTgt * 100.0, 1)) : -1;

                        return new {
                            DeptName = deptName,
                            EmployeeCount = employeeCount,
                            TotalTarget = totalTarget,
                            TotalActual = totalActual,
                            MtdRate = mtdRate,
                            HRate = hRate,
                            IRate = iRate,
                            StRate = stRate,
                            ORate = oRate,
                            CRate = cRate,
                            P5mRate = p5mRate,
                            DeptCloseRate = deptCloseRate,
                            HAct = hAct, HTgt = hTgt,
                            IAct = iAct, ITgt = iTgt,
                            StAct = stAct, StTgt = stTgt,
                            OAct = oAct, OTgt = oTgt,
                            CAct = cAct, CTgt = cTgt,
                            P5mAct = p5mAct, P5mTgt = p5mTgt,
                            ApTotal = deptEffectiveTotalAp,
                            ApClosed = deptEffectiveClosedAp
                        };
                    })
                    .ToList();

                int maxDeptTarget = rawDeptList.Any() ? rawDeptList.Max(d => d.TotalTarget) : 1;
                if (maxDeptTarget <= 0) maxDeptTarget = 1;

                var deptAchievements = rawDeptList.Select(d => {
                    double scoreClose = Math.Min(100.0, Math.Max(0.0, d.DeptCloseRate));
                    string dDeptKey = (d.DeptName ?? "").Trim();
                    double scoreKualitas = (deptQualityStats.TryGetValue(dDeptKey, out var dQ) && dQ.TotalRated > 0)
                        ? dQ.ScoreKualitas
                        : (d.TotalActual > 0 ? 100.0 : 0.0);
                    double scoreCapaian = Math.Min(100.0, Math.Max(0.0, d.MtdRate));
                    double scoreBeban = (d.TotalTarget > 0 && maxDeptTarget > 0)
                        ? (d.TotalTarget >= maxDeptTarget ? 100.0 : Math.Min(100.0, Math.Max(0.0, (Math.Log10(d.TotalTarget + 1) / Math.Log10(maxDeptTarget + 1)) * 100.0)))
                        : 0.0;

                    double ptsClose = Math.Round(scoreClose * 0.30, 2);
                    double ptsKualitas = Math.Round(scoreKualitas * 0.25, 2);
                    double ptsCapaian = Math.Round(scoreCapaian * 0.35, 2);
                    double ptsBeban = Math.Round(scoreBeban * 0.10, 2);
                    double totalScore = Math.Round(ptsClose + ptsKualitas + ptsCapaian + ptsBeban, 2);

                    return new DepartmentAchievementViewModel
                    {
                        DepartmentName = d.DeptName ?? "",
                        EmployeeCount = d.EmployeeCount,
                        TotalTarget = d.TotalTarget,
                        TotalActual = d.TotalActual,
                        MtdAchievementRate = d.MtdRate,
                        MtdHazardRate = d.HRate,
                        MtdInspeksiRate = d.IRate,
                        MtdSafetyTalkRate = d.StRate,
                        MtdObservasiRate = d.ORate,
                        MtdCoachingRate = d.CRate,
                        MtdP5mRate = d.P5mRate,
                        MtdCloseRate = d.DeptCloseRate,
                        ScoreCloseRate = Math.Round(scoreClose, 1),
                        ScoreKualitas = Math.Round(scoreKualitas, 1),
                        ScoreCapaian = Math.Round(scoreCapaian, 1),
                        ScoreSkalaBeban = Math.Round(scoreBeban, 1),
                        PtsClose = ptsClose,
                        PtsKualitas = ptsKualitas,
                        PtsCapaian = ptsCapaian,
                        PtsBeban = ptsBeban,
                        TotalScore = totalScore,
                        MaxTargetDept = maxDeptTarget,
                        HazardActual = d.HAct, HazardTarget = d.HTgt,
                        InspeksiActual = d.IAct, InspeksiTarget = d.ITgt,
                        SafetyTalkActual = d.StAct, SafetyTalkTarget = d.StTgt,
                        ObservasiActual = d.OAct, ObservasiTarget = d.OTgt,
                        CoachingActual = d.CAct, CoachingTarget = d.CTgt,
                        P5mActual = d.P5mAct, P5mTarget = d.P5mTgt,
                        ApTotal = d.ApTotal, ApClosed = d.ApClosed
                    };
                })
                .OrderBy(d => d.TotalTarget == 0 ? 1 : 0)
                .ThenByDescending(d => d.TotalScore)
                .ThenByDescending(d => d.MtdCloseRate)
                .ThenByDescending(d => d.MtdAchievementRate)
                .ToList();

                var activeDeptAchievements = deptAchievements.Where(d => d.TotalTarget > 0).ToList();
                ViewBag.DepartmentAchievements = activeDeptAchievements.Where(d => !(d.TotalTarget > 0 && d.MtdAchievementRate == 0)).ToList();
                ViewBag.DepartmentRedZone = activeDeptAchievements.Where(d => d.TotalTarget > 0 && d.MtdAchievementRate == 0).ToList();

                IEnumerable<dynamic> filteredEmployees;
                if (string.Equals(targetFilter, "nontarget_pengawas", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = employees.Where(e => (bool)e.isPotentialSupervisorNonSap);
                }
                else if (string.Equals(targetFilter, "nonstaff_targeted", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = employees.Where(e => (bool)e.isNonStaffTargetedSap);
                }
                else if (string.Equals(targetFilter, "nontarget_active", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = employees.Where(e => (bool)e.isNonTarget && (bool)e.isActivelyReporting);
                }
                else if (string.Equals(targetFilter, "nontarget", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = employees.Where(e => (bool)e.isNonTarget);
                }
                else if (string.Equals(targetFilter, "all", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmployees = employees;
                }
                else // default "target"
                {
                    filteredEmployees = employees.Where(e => (bool)e.isTargetSap);
                }

                int maxTargetPlayerComp = filteredEmployees
                    .Where(e => (bool)e.isTargetSap)
                    .Select(e => (int)e.mtdTotalTarget)
                    .DefaultIfEmpty(1)
                    .Max();
                if (maxTargetPlayerComp <= 0) maxTargetPlayerComp = 1;

                var sortedEmployees = filteredEmployees.Select(e => {
                    int empTarget = (int)e.mtdTotalTarget;
                    int empActual = (int)e.mtdTotalActual;
                    string dept = (string)e.departmentName ?? "";

                    double closeRate = (double)e.closeRate;
                    double complianceRate = (double)e.complianceRate;
                    string eNikAll = ((string)e.nik ?? "").Trim();
                    double scoreCloseRate = Math.Min(100.0, Math.Max(0.0, closeRate));
                    double scoreKualitas = (nikQualityStats.TryGetValue(eNikAll, out var empQAll) && empQAll.TotalRated > 0)
                        ? empQAll.ScoreKualitas
                        : (empActual > 0 ? 100.0 : 0.0);
                    double scoreCapaian = Math.Min(100.0, Math.Max(0.0, complianceRate));
                    double scoreSkalaBeban = (empTarget > 0 && maxTargetPlayerComp > 0)
                        ? Math.Min(100.0, Math.Max(0.0, ((double)empTarget / maxTargetPlayerComp) * 100.0))
                        : ((bool)e.isActivelyReporting ? 100.0 : 0.0);

                    double ptsClose = Math.Round(scoreCloseRate * 0.30, 2);
                    double ptsKualitas = Math.Round(scoreKualitas * 0.25, 2);
                    double ptsCapaian = Math.Round(scoreCapaian * 0.35, 2);
                    double ptsBeban = Math.Round(scoreSkalaBeban * 0.10, 2);
                    double totalScore = Math.Round(ptsClose + ptsKualitas + ptsCapaian + ptsBeban, 2);

                    return new {
                        name = (string)e.karyawanName,
                        nik = (string)e.nik,
                        companyId = selectedCompany.PerusahaanId,
                        companyName = selectedCompany.NamaPerusahaan ?? "",
                        departmentName = (string)e.departmentName,
                        jabatanName = (string)e.jabatanName,
                        namaJabatanExisting = (string?)e.namaJabatanExisting,
                        namaJabatanStandar = (string?)e.namaJabatanStandar,
                        kategoriPengawas = (string?)e.kategoriPengawas,
                        kategoriMapping = (string?)e.kategoriMapping,
                        alasanTargetZero = (string?)e.alasanTargetZero,
                        isPotentialSupervisorNonSap = (bool)(e.isPotentialSupervisorNonSap ?? false),
                        isNonStaffTargetedSap = (bool)(e.isNonStaffTargetedSap ?? false),
                        isTargetSap = (bool)e.isTargetSap,
                        isNonTarget = (bool)e.isNonTarget,
                        isActivelyReporting = (bool)e.isActivelyReporting,
                        totalActualAll = (int)e.totalActualAll,
                        complianceRate = complianceRate,
                        closeRate = closeRate,
                        crCreatorScore = (double)(e.crCreatorScore ?? 100.0),
                        crPicScore = (double)(e.crPicScore ?? 100.0),
                        crCreatedTotal = (int)(e.crCreatedTotal ?? 0),
                        crCreatedClosedFull = (int)(e.crCreatedClosedFull ?? 0),
                        crCreatedClosedSelf = (int)(e.crCreatedClosedSelf ?? 0),
                        crCreatedOpen = (int)(e.crCreatedOpen ?? 0),
                        crAssignedTotal = (int)(e.crAssignedTotal ?? 0),
                        crAssignedClosed = (int)(e.crAssignedClosed ?? 0),
                        scoreCloseRate = Math.Round(scoreCloseRate, 1),
                        scoreKualitas = Math.Round(scoreKualitas, 1),
                        scoreCapaian = Math.Round(scoreCapaian, 1),
                        scoreSkalaBeban = Math.Round(scoreSkalaBeban, 1),
                        ptsClose = ptsClose,
                        ptsKualitas = ptsKualitas,
                        ptsCapaian = ptsCapaian,
                        ptsBeban = ptsBeban,
                        totalScore = totalScore,
                        maxTargetPlayer = maxTargetPlayerComp,
                        mtdTotalTarget = empTarget,
                        mtdTotalActual = empActual,
                        onsiteDays = (int)e.onsiteDays,
                        hasRoster = (bool)e.hasRoster,
                        isOneSync = (bool)(e.isOneSync ?? false),
                        isNewHire = (bool)(e.isNewHire ?? false),
                        tanggalMasukStr = (string?)e.tanggalMasukStr,
                        targetCompletionTime = (DateTime?)e.targetCompletionTime,
                        lastReportTime = (DateTime?)e.lastReportTime,
                        completionOrLastReportTime = (DateTime?)e.completionOrLastReportTime,
                        completionTimeStr = (string?)e.completionTimeStr,
                        isTargetCompleted = (bool)(e.isTargetCompleted ?? false),
                        hazard = new { actual = (int)e.hazard.actual, target = (int)e.hazard.target },
                        inspeksi = new { actual = (int)e.inspeksi.actual, target = (int)e.inspeksi.target },
                        safetyTalk = new { actual = (int)e.safetyTalk.actual, target = (int)e.safetyTalk.target },
                        observasi = new { actual = (int)e.observasi.actual, target = (int)e.observasi.target },
                        coaching = new { actual = (int)e.coaching.actual, target = (int)e.coaching.target },
                        p5m = new { actual = (int)e.p5m.actual, target = (int)e.p5m.target }
                    };
                });

                var sortedByVolume = sortedEmployees
                    .OrderBy(e => (e.mtdTotalTarget == 0 && !e.isActivelyReporting) ? 1 : 0)
                    .ThenByDescending(e => (int)e.totalActualAll)
                    .ThenByDescending(e => (double)e.totalScore)
                    .ThenByDescending(e => (double)e.complianceRate)
                    .ToList();

                ViewBag.TotalPlayerCount = sortedEmployees.Count();
                if (string.Equals(targetFilter, "nontarget_pengawas", StringComparison.OrdinalIgnoreCase))
                {
                    ViewBag.Employees = sortedEmployees
                        .OrderBy(e => e.departmentName)
                        .ThenBy(e => e.name)
                        .ToList();
                    ViewBag.TopReporters = ViewBag.Employees;
                }
                else
                {
                    var sortedList = sortedEmployees
                        .OrderBy(e => (e.mtdTotalTarget == 0 && !e.isActivelyReporting) ? 1 : 0)
                        .ThenByDescending(e => (double)e.totalScore) // Penempatan ranking perkaryawan mengacu pada Skor PTS (konsisten dengan Klasemen Perusahaan & Departemen)
                        .ThenByDescending(e => (double)e.complianceRate)
                        .ThenByDescending(e => (double)e.closeRate)
                        .ThenBy(e => (DateTime)(e.completionOrLastReportTime ?? DateTime.MaxValue)) // Jika nilai sama: ambil yang tercepat tuntas/lapor di bulan berjalan
                        .ThenByDescending(e => (int)e.totalActualAll) // Nilai tambah: keaktifan terus membuat laporan safety riil saat PTS & waktu sama
                        .ThenByDescending(e => (int)(e.hazard.actual + e.inspeksi.actual + e.safetyTalk.actual + e.observasi.actual + e.coaching.actual + e.p5m.actual))
                        .ToList();

                    // Pada Klasemen Internal (Klub / Departemen), sediakan seluruh anggota skuad perusahaan
                    // agar ketika user mengklik departemen manapun di tabel klasemen, seluruh anggota skuad departemen tersebut tampil lengkap
                    ViewBag.Employees = sortedList;
                    ViewBag.TopReporters = sortedByVolume;
                }
            }

            return View();
        }

        private async Task<LeagueAwardsViewModel> BuildLeagueAwardsDataAsync(
            int selectedYear,
            int selectedMonth,
            List<PerusahaanView> allCompanies,
            List<PerusahaanView> allowedCompanies,
            List<PerusahaanHierarchyRelationView> relations)
        {
            var model = new LeagueAwardsViewModel
            {
                Year = selectedYear,
                Month = selectedMonth
            };

            var qualitySummary = await _qualityService.GetMonthlyQualityStatsAsync(selectedYear, selectedMonth);
            var nikQualityStats = qualitySummary.NikStats;
            var deptQualityStats = qualitySummary.DeptStats;
            var compQualityStats = qualitySummary.CompStats;
            var monthlyActionPlans = await GetMonthlyActionPlansAsync(selectedYear, selectedMonth);

            var startOfMonthM = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonthM = startOfMonthM.AddMonths(1).AddTicks(-1);
            bool isCurrentNewPolicy = (selectedYear > 2026) || (selectedYear == 2026 && selectedMonth >= 9);
            double wClose = isCurrentNewPolicy ? 0.30 : 0.40;
            double wKualitas = 0.25;
            double wCapaian = isCurrentNewPolicy ? 0.35 : 0.20;
            double wBeban = isCurrentNewPolicy ? 0.10 : 0.15;

            var allHazardsMonth = (await _context.HazardReports
                .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && h.Tanggal >= startOfMonthM && h.Tanggal <= endOfMonthM && h.Nik != null)
                .Select(h => new { h.PerusahaanId, Nik = h.Nik.Trim(), h.Tanggal, h.Waktu, h.Lokasi, h.StatusTemuan, Temuan = h.Temuan.Substring(0, 100) })
                .Distinct()
                .ToListAsync())
                .Select(h => new { h.PerusahaanId, h.Nik, h.StatusTemuan })
                .ToList();

            var hazardCounts = allHazardsMonth.GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var closedHazardCounts = allHazardsMonth.Where(h => IsClosedStatus(h.StatusTemuan)).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());

            var companiesToCompare = allowedCompanies
                .Where(c => !ExcludedCompanies.IsExcluded(c.PerusahaanId))
                .ToList();

            var empsByCompany = new Dictionary<int, List<dynamic>>();
            var companyRaw = new List<(PerusahaanView Comp, int EmpCount, int TotalTarget, int TotalActual, double MtdRate, double CloseRate)>();

            foreach (var comp in companiesToCompare)
            {
                var compEmps = await GetEmployeesComplianceData(comp.PerusahaanId, null, selectedYear, selectedMonth, null, includeNonTarget: false);
                var targetEmps = compEmps.Where(e => (bool)e.isTargetSap).ToList();
                empsByCompany[comp.PerusahaanId] = targetEmps;

                int totalTarget = targetEmps.Sum(e => (int)e.mtdTotalTarget);
                int totalActual = targetEmps.Sum(e => (int)e.mtdTotalActual);
                if (totalTarget <= 0) continue;

                var compAssignedAp = monthlyActionPlans.Where(a => a.PerusahaanId == comp.PerusahaanId).ToList();
                int compApTotal = compAssignedAp.Count;
                int compApClosed = compAssignedAp.Count(a => IsClosedStatus(a.Status));
                int hC = hazardCounts.TryGetValue(comp.PerusahaanId, out int hcVal) ? hcVal : 0;
                int hCClosed = closedHazardCounts.TryGetValue(comp.PerusahaanId, out int hccVal) ? hccVal : 0;

                int effTotAp = compApTotal >= hC && compApTotal > 0 ? compApTotal : hC;
                int effClAp = compApTotal >= hC && compApTotal > 0 ? compApClosed : hCClosed;
                double closeRate = effTotAp > 0 ? Math.Round(Math.Min(100.0, (double)effClAp / effTotAp * 100.0), 1) : 100.0;
                double mtdRate = Math.Min(100.0, Math.Round((double)totalActual / totalTarget * 100.0, 1));

                companyRaw.Add((comp, targetEmps.Count, totalTarget, totalActual, mtdRate, closeRate));
            }

            int maxTargetAll = companyRaw.Any() ? companyRaw.Max(x => x.TotalTarget) : 1;
            if (maxTargetAll <= 0) maxTargetAll = 1;

            var scoredCompanies = companyRaw.Select(x =>
            {
                double scorePencapaian = Math.Min(100.0, Math.Max(0.0, x.MtdRate));
                double scoreSkalaBeban = x.TotalTarget >= maxTargetAll
                    ? 100.0
                    : Math.Min(100.0, Math.Max(0.0, (Math.Log10(x.TotalTarget + 1) / Math.Log10(maxTargetAll + 1)) * 100.0));
                double scoreCloseRate = x.CloseRate;
                double scoreKualitas = (compQualityStats.TryGetValue(x.Comp.PerusahaanId, out var cQ) && cQ.TotalRated > 0)
                    ? cQ.ScoreKualitas
                    : (x.TotalActual > 0 ? 100.0 : 0.0);

                double totalScore = Math.Round(
                    Math.Round(scoreCloseRate * wClose, 2) +
                    Math.Round(scoreKualitas * wKualitas, 2) +
                    Math.Round(scorePencapaian * wCapaian, 2) +
                    Math.Round(scoreSkalaBeban * wBeban, 2), 2);

                return new AwardCompanyItem
                {
                    CompanyId = x.Comp.PerusahaanId,
                    CompanyName = x.Comp.NamaPerusahaan ?? "",
                    PjoName = x.Comp.NamaPjo ?? "-",
                    TipePerusahaanId = x.Comp.TipePerusahaanId,
                    EmployeeCount = x.EmpCount,
                    TotalTarget = x.TotalTarget,
                    TotalActual = x.TotalActual,
                    MtdAchievementRate = x.MtdRate,
                    MtdCloseRate = Math.Round(scoreCloseRate, 1),
                    ScoreKualitas = Math.Round(scoreKualitas, 1),
                    ScoreSkalaBeban = Math.Round(scoreSkalaBeban, 1),
                    TotalScore = totalScore
                };
            }).ToList();

            // Helper: compute scored departments for any company
            List<DepartmentAchievementViewModel> ComputeScoredDeptsForCompany(int targetCompanyId, List<dynamic> targetEmps)
            {
                if (targetEmps == null || !targetEmps.Any()) return new List<DepartmentAchievementViewModel>();

                var rawDepts = targetEmps
                    .GroupBy(e => (string)e.departmentName)
                    .Select(g =>
                    {
                        string deptName = g.Key ?? "";
                        int totalTarget = g.Sum(e => (int)e.mtdTotalTarget);
                        int totalActual = g.Sum(e => (int)e.mtdTotalActual);
                        var deptAssignedAp = monthlyActionPlans.Where(a =>
                            a.PerusahaanId == targetCompanyId &&
                            ((!string.IsNullOrEmpty(a.DepartemenPja) && string.Equals(a.DepartemenPja.Trim(), deptName.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                             (!string.IsNullOrEmpty(a.DepartemenPic) && string.Equals(a.DepartemenPic.Trim(), deptName.Trim(), StringComparison.OrdinalIgnoreCase)))
                        ).ToList();
                        int totAp = deptAssignedAp.Count;
                        int clAp = deptAssignedAp.Count(a => IsClosedStatus(a.Status));
                        double closeRate = totAp > 0 ? Math.Round(Math.Min(100.0, (double)clAp / totAp * 100.0), 1) : 100.0;
                        double mtdRate = totalTarget > 0 ? Math.Min(100.0, Math.Round((double)totalActual / totalTarget * 100.0, 1)) : 0;
                        return new { DeptName = deptName, EmployeeCount = g.Count(), TotalTarget = totalTarget, TotalActual = totalActual, MtdRate = mtdRate, CloseRate = closeRate };
                    })
                    .Where(d => d.TotalTarget > 0)
                    .ToList();

                int maxDeptTarget = rawDepts.Any() ? rawDepts.Max(d => d.TotalTarget) : 1;
                if (maxDeptTarget <= 0) maxDeptTarget = 1;

                return rawDepts.Select(d =>
                {
                    double scoreClose = Math.Min(100.0, Math.Max(0.0, d.CloseRate));
                    double scoreKualitas = (deptQualityStats.TryGetValue((d.DeptName ?? "").Trim(), out var dQ) && dQ.TotalRated > 0)
                        ? dQ.ScoreKualitas
                        : (d.TotalActual > 0 ? 100.0 : 0.0);
                    double scoreCapaian = Math.Min(100.0, Math.Max(0.0, d.MtdRate));
                    double scoreBeban = d.TotalTarget >= maxDeptTarget
                        ? 100.0
                        : Math.Min(100.0, Math.Max(0.0, (Math.Log10(d.TotalTarget + 1) / Math.Log10(maxDeptTarget + 1)) * 100.0));

                    double totalScore = Math.Round(
                        Math.Round(scoreClose * wClose, 2) +
                        Math.Round(scoreKualitas * wKualitas, 2) +
                        Math.Round(scoreCapaian * wCapaian, 2) +
                        Math.Round(scoreBeban * wBeban, 2), 2);

                    return new DepartmentAchievementViewModel
                    {
                        DepartmentName = d.DeptName ?? "",
                        EmployeeCount = d.EmployeeCount,
                        TotalTarget = d.TotalTarget,
                        TotalActual = d.TotalActual,
                        MtdAchievementRate = d.MtdRate,
                        MtdCloseRate = d.CloseRate,
                        ScoreCloseRate = Math.Round(scoreClose, 1),
                        ScoreKualitas = Math.Round(scoreKualitas, 1),
                        ScoreCapaian = Math.Round(scoreCapaian, 1),
                        ScoreSkalaBeban = Math.Round(scoreBeban, 1),
                        TotalScore = totalScore
                    };
                })
                .OrderByDescending(d => d.TotalScore)
                .ThenByDescending(d => d.MtdCloseRate)
                .ThenByDescending(d => d.MtdAchievementRate)
                .ToList();
            }

            // 1. Indexim Departments (companyId = 1)
            if (empsByCompany.TryGetValue(1, out var indeximTargetEmps) && indeximTargetEmps.Any())
            {
                var scoredDepts = ComputeScoredDeptsForCompany(1, indeximTargetEmps);
                var activeDepts = scoredDepts.Where(d => d.MtdAchievementRate > 0).ToList();
                var redZoneDepts = scoredDepts.Where(d => d.MtdAchievementRate == 0).OrderByDescending(d => d.TotalTarget).ToList();

                model.TopDepts = activeDepts.Take(3).ToList();
                model.BestDept = model.TopDepts.FirstOrDefault();
                model.BottomDepts = redZoneDepts.Concat(activeDepts.OrderBy(d => d.TotalScore)).Take(3).ToList();
                model.WorstDept = model.BottomDepts.FirstOrDefault();
            }

            // 2. Main Contractors (TipePerusahaanId == 2) & Sub Contractors (TipePerusahaanId == 3)
            var maincons = scoredCompanies.Where(c => c.TipePerusahaanId == 2 && c.CompanyId != 1).ToList();
            var activeMaincons = maincons.Where(c => c.MtdAchievementRate > 0).OrderByDescending(c => c.TotalScore).ThenByDescending(c => c.MtdCloseRate).ThenByDescending(c => c.MtdAchievementRate).ToList();
            model.TopMaincons = activeMaincons.Take(3).ToList();
            model.BestMaincon = model.TopMaincons.FirstOrDefault();
            model.WorstMainconRedZone = maincons.Where(c => c.MtdAchievementRate == 0).OrderByDescending(c => c.TotalTarget).ToList();
            model.WorstMainconActive = activeMaincons.OrderBy(c => c.TotalScore).Take(3).ToList();

            var subcons = scoredCompanies.Where(c => c.TipePerusahaanId == 3).ToList();
            var activeSubcons = subcons.Where(c => c.MtdAchievementRate > 0).OrderByDescending(c => c.TotalScore).ThenByDescending(c => c.MtdCloseRate).ThenByDescending(c => c.MtdAchievementRate).ToList();
            model.TopSubcons = activeSubcons.Take(3).ToList();
            model.BestSubcon = model.TopSubcons.FirstOrDefault();
            model.WorstSubconRedZone = subcons.Where(c => c.MtdAchievementRate == 0).OrderByDescending(c => c.TotalTarget).ToList();
            model.WorstSubconActive = activeSubcons.OrderBy(c => c.TotalScore).Take(3).ToList();

            // Helper to score & rank employees across a set of company IDs
            List<AwardEmployeeItem> RankEmployees(IEnumerable<int> companyIds)
            {
                var pool = companyIds
                    .Where(cid => empsByCompany.ContainsKey(cid))
                    .SelectMany(cid => empsByCompany[cid].Select(e => new { CompId = cid, Emp = e }))
                    .ToList();
                if (!pool.Any()) return new List<AwardEmployeeItem>();

                int maxTgt = pool.Select(x => (int)x.Emp.mtdTotalTarget).DefaultIfEmpty(1).Max();
                if (maxTgt <= 0) maxTgt = 1;

                var compLookup = allCompanies.ToDictionary(c => c.PerusahaanId, c => c.NamaPerusahaan ?? "");

                return pool.Select(x =>
                {
                    var e = x.Emp;
                    int empTarget = (int)e.mtdTotalTarget;
                    int empActual = (int)e.mtdTotalActual;
                    string eNik = ((string)e.nik ?? "").Trim();
                    double closeRate = Math.Min(100.0, Math.Max(0.0, (double)e.closeRate));
                    double complianceRate = Math.Min(100.0, Math.Max(0.0, (double)e.complianceRate));
                    double scoreKualitas = (nikQualityStats.TryGetValue(eNik, out var empQ) && empQ.TotalRated > 0)
                        ? empQ.ScoreKualitas
                        : (empActual > 0 ? 100.0 : 0.0);
                    double scoreSkalaBeban = empTarget > 0 ? Math.Min(100.0, Math.Max(0.0, ((double)empTarget / maxTgt) * 100.0)) : 0.0;
                    double totalScore = Math.Round(
                        Math.Round(closeRate * 0.30, 2) +
                        Math.Round(scoreKualitas * 0.25, 2) +
                        Math.Round(complianceRate * 0.35, 2) +
                        Math.Round(scoreSkalaBeban * 0.10, 2), 2);

                    return new
                    {
                        Item = new AwardEmployeeItem
                        {
                            Nik = eNik,
                            Name = (string)e.karyawanName ?? "",
                            CompanyId = x.CompId,
                            CompanyName = compLookup.TryGetValue(x.CompId, out var cname) ? cname : "",
                            DepartmentName = (string)e.departmentName ?? "",
                            JabatanName = (string)e.jabatanName ?? "",
                            TotalTarget = empTarget,
                            TotalActual = empActual,
                            TotalActualAll = (int)e.totalActualAll,
                            OnsiteDays = (int)e.onsiteDays,
                            ComplianceRate = Math.Round(complianceRate, 1),
                            CloseRate = Math.Round(closeRate, 1),
                            ScoreKualitas = Math.Round(scoreKualitas, 1),
                            ScoreSkalaBeban = Math.Round(scoreSkalaBeban, 1),
                            TotalScore = totalScore
                        },
                        CompletionTime = (DateTime?)e.completionOrLastReportTime ?? DateTime.MaxValue
                    };
                })
                .OrderByDescending(x => x.Item.TotalScore)
                .ThenByDescending(x => x.Item.ComplianceRate)
                .ThenByDescending(x => x.Item.CloseRate)
                .ThenBy(x => x.CompletionTime)
                .ThenByDescending(x => x.Item.TotalActualAll)
                .Select(x => x.Item)
                .ToList();
            }

            // 3. Best Individual PT Indexim Coalindo (Rank 1, 2, 3)
            model.IndeximTop3 = RankEmployees(new[] { 1 }).Take(3).ToList();

            // 4. KPP (4), MGE (5), UDU (3) Groups
            var mainconTargets = new (int Id, string Code, string Name)[]
            {
                (4, "KPP", "PT KALIMANTAN PRIMA PERSADA"),
                (5, "MGE", "PT MEGA GLOBAL ENERGY"),
                (3, "UDU", "PT UNGGUL DINAMIKA UTAMA")
            };

            foreach (var mc in mainconTargets)
            {
                var childIds = new HashSet<int>();
                foreach (var c in companiesToCompare)
                {
                    if (c.PerusahaanIndukId == mc.Id && c.PerusahaanId != mc.Id) childIds.Add(c.PerusahaanId);
                }
                foreach (var r in relations)
                {
                    if (r.ParentCompanyId == mc.Id && r.ChildCompanyId.HasValue && r.ChildCompanyId.Value != mc.Id
                        && !ExcludedCompanies.IsExcluded(r.ChildCompanyId.Value))
                    {
                        childIds.Add(r.ChildCompanyId.Value);
                    }
                }

                var intiChildIds = childIds
                    .Where(cid => allCompanies.Any(c => c.PerusahaanId == cid && CoreCompanyNames.Contains(c.NamaPerusahaan ?? "")))
                    .ToList();
                var nonIntiChildIds = childIds.Where(cid => !intiChildIds.Contains(cid)).ToList();

                var compObj = allCompanies.FirstOrDefault(c => c.PerusahaanId == mc.Id);
                var groupVm = new MainconAwardGroupViewModel
                {
                    CompanyId = mc.Id,
                    ShortCode = mc.Code,
                    CompanyName = compObj?.NamaPerusahaan ?? mc.Name,
                    TopDepts = empsByCompany.TryGetValue(mc.Id, out var mcEmps)
                        ? ComputeScoredDeptsForCompany(mc.Id, mcEmps).Where(d => d.MtdAchievementRate > 0).Take(3).ToList()
                        : new List<DepartmentAchievementViewModel>(),
                    TopIndividuals = RankEmployees(new[] { mc.Id }).Take(3).ToList(),
                    MitraIntiNames = allCompanies.Where(c => intiChildIds.Contains(c.PerusahaanId)).Select(c => c.NamaPerusahaan ?? "").OrderBy(n => n).ToList(),
                    TopMitraIntiEmployees = RankEmployees(intiChildIds).Take(3).ToList(),
                    TopMitraNonIntiCompanies = scoredCompanies
                        .Where(c => nonIntiChildIds.Contains(c.CompanyId) && c.MtdAchievementRate > 0)
                        .OrderByDescending(c => c.TotalScore)
                        .ThenByDescending(c => c.MtdCloseRate)
                        .Take(3)
                        .ToList(),
                    TopMitraNonIntiEmployees = RankEmployees(nonIntiChildIds).Take(3).ToList()
                };
                model.MainconGroups.Add(groupVm);
            }

            return model;
        }

        [HttpGet]
        public async Task<IActionResult> ExportLeagueToExcel(int? companyId = null, string mode = "dept", string? departmentName = null, int? year = null, int? month = null, string targetFilter = "target", int? parentId = null)
        {
            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;

            string[] monthNames = { "", "Januari", "Februari", "Maret", "April", "Mei", "Juni", "Juli", "Agustus", "September", "Oktober", "November", "Desember" };
            string monthName = (selectedMonth >= 1 && selectedMonth <= 12) ? monthNames[selectedMonth] : selectedMonth.ToString();
            string periodFormatted = $"{monthName.ToUpper()} {selectedYear}";

            var (resolvedCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var isAdmin = User.IsInRole("Admin");
            var jobTitle = User.FindFirst("JobTitle")?.Value;
            var department = User.FindFirst("Department")?.Value;
            bool isSafetyRole = CheckIsSafetyRole(jobTitle, department, isAdmin);

            var allCompanies = await _context.Perusahaans
                .Where(p => p.StatusAktif)
                .OrderBy(p => p.NamaPerusahaan)
                .ToListAsync();

            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isOwnerRole = string.Equals(roleClaim, "Owner", StringComparison.OrdinalIgnoreCase);
            var userCompanyStr = User.FindFirst("CompanyId")?.Value;
            int? loggedInUserCompanyId = int.TryParse(userCompanyStr, out int parsedCid) && parsedCid > 0 ? parsedCid : resolvedCompanyId;
            var isTopCompany = loggedInUserCompanyId.HasValue && loggedInUserCompanyId.Value == 1;
            bool isTopParent = isAdmin || isOwnerRole || isTopCompany;

            List<PerusahaanView> allowedCompanies;
            if (isTopParent)
            {
                allowedCompanies = allCompanies.Where(p => !ExcludedCompanies.IsExcluded(p.PerusahaanId)).ToList();
            }
            else
            {
                allowedCompanies = allCompanies
                    .Where(p => allowedCompanyIds.Contains(p.PerusahaanId) && !ExcludedCompanies.IsExcluded(p.PerusahaanId))
                    .ToList();
            }

            if (allowedCompanies == null || !allowedCompanies.Any())
            {
                return RedirectToAction("Index", "Home");
            }

            int defaultCompanyId = 0;
            if (isTopParent)
            {
                defaultCompanyId = 1;
            }
            else
            {
                defaultCompanyId = loggedInUserCompanyId ?? (allowedCompanies.Any() ? allowedCompanies.First().PerusahaanId : 1);
            }

            int selectedCompanyId = companyId ?? defaultCompanyId;
            if (!isTopParent && !allowedCompanyIds.Contains(selectedCompanyId))
            {
                selectedCompanyId = defaultCompanyId;
            }

            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();
            bool isUserParent = isTopParent || (loggedInUserCompanyId.HasValue && CheckIsCompanyParent(loggedInUserCompanyId.Value, allCompanies, relations));
            if (!isTopParent && !isUserParent && (mode == "company" || mode == "core"))
            {
                mode = "dept";
            }

            var selectedCompany = allCompanies.FirstOrDefault(c => c.PerusahaanId == selectedCompanyId) ?? allowedCompanies.First();

            int? effectiveParentScope = null;

            if (!isTopParent)
            {
                if (loggedInUserCompanyId.HasValue && selectedCompanyId != loggedInUserCompanyId.Value)
                {
                    effectiveParentScope = loggedInUserCompanyId.Value;
                }
                else
                {
                    // User viewing their own company (e.g. Hexindo viewing Hexindo):
                    // Harus tetap bisa melihat seluruh sesama rekan karyawannya (tidak disekat per node/parent)
                    effectiveParentScope = null;
                }
            }
            else
            {
                if (parentId.HasValue && parentId.Value > 0)
                {
                    effectiveParentScope = parentId.Value;
                }
            }

            List<dynamic> employeesData = new List<dynamic>();
            var companyStandings = new List<dynamic>();
            var deptAchievements = new List<DepartmentAchievementViewModel>();

            string modeLabel = mode == "company" ? "Super League (Antar Perusahaan)" : (mode == "core" ? "Liga Perusahaan Inti" : "Klasemen Internal (Departemen)");

            var qualitySummary = await _qualityService.GetMonthlyQualityStatsAsync(selectedYear, selectedMonth);
            var nikQualityStats = qualitySummary.NikStats;
            var deptQualityStats = qualitySummary.DeptStats;
            var compQualityStats = qualitySummary.CompStats;

            if (mode == "company" || mode == "core")
            {
                HashSet<int> targetCompanyIds;
                if (isTopParent)
                {
                    targetCompanyIds = allCompanies.Select(c => c.PerusahaanId).ToHashSet();
                }
                else
                {
                    int scopeRootId = loggedInUserCompanyId ?? selectedCompany.PerusahaanId;
                    targetCompanyIds = BuildCompanyHierarchyScope(scopeRootId, allCompanies, relations);
                }

                var companiesToCompare = allowedCompanies
                    .Where(c => targetCompanyIds.Contains(c.PerusahaanId) && !ExcludedCompanies.IsExcluded(c.PerusahaanId))
                    .ToList();
                
                if (mode == "core")
                {
                    companiesToCompare = companiesToCompare.Where(c => CoreCompanyNames.Contains(c.NamaPerusahaan ?? "")).ToList();
                }

                bool includeNonTarget = !string.Equals(targetFilter, "target", StringComparison.OrdinalIgnoreCase);
                var allEmployees = new List<dynamic>();
                var monthlyActionPlans = await GetMonthlyActionPlansAsync(selectedYear, selectedMonth);

                var startOfMonthM = new DateTime(selectedYear, selectedMonth, 1);
                var endOfMonthM = startOfMonthM.AddMonths(1).AddTicks(-1);

                var allHazardsMonth = (await _context.HazardReports
                    .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && h.Tanggal >= startOfMonthM && h.Tanggal <= endOfMonthM && h.Nik != null)
                    .Select(h => new { h.PerusahaanId, Nik = h.Nik.Trim(), h.Tanggal, h.Waktu, h.Lokasi, h.StatusTemuan, Temuan = h.Temuan.Substring(0, 100) })
                    .Distinct()
                    .ToListAsync())
                    .Select(h => new { h.PerusahaanId, h.Nik, h.StatusTemuan })
                    .ToList();

                var hazardCounts = allHazardsMonth.GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
                var closedHazardCounts = allHazardsMonth.Where(h => IsClosedStatus(h.StatusTemuan)).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());

                foreach (var comp in companiesToCompare)
                {
                    int? compParentScope = (mode == "company" || mode == "core")
                        ? null
                        : ((selectedCompanyId > 0 && selectedCompanyId != comp.PerusahaanId) ? selectedCompanyId : effectiveParentScope);

                    var compEmps = await GetEmployeesComplianceData(comp.PerusahaanId, null, selectedYear, selectedMonth, compParentScope, includeNonTarget: includeNonTarget);
                    allEmployees.AddRange(compEmps);

                    var targetEmps = compEmps.Where(e => (bool)e.isTargetSap).ToList();

                    int totalTarget = targetEmps.Sum(e => (int)e.mtdTotalTarget);
                    int totalActual = targetEmps.Sum(e => (int)e.mtdTotalActual);

                    int hAct = targetEmps.Sum(e => Math.Min((int)e.hazard.actual, (int)e.hazard.target));
                    int hTgt = targetEmps.Sum(e => (int)e.hazard.target);

                    int iAct = targetEmps.Sum(e => Math.Min((int)e.inspeksi.actual, (int)e.inspeksi.target));
                    int iTgt = targetEmps.Sum(e => (int)e.inspeksi.target);

                    int stAct = targetEmps.Sum(e => Math.Min((int)e.safetyTalk.actual, (int)e.safetyTalk.target));
                    int stTgt = targetEmps.Sum(e => (int)e.safetyTalk.target);

                    int oAct = targetEmps.Sum(e => Math.Min((int)e.observasi.actual, (int)e.observasi.target));
                    int oTgt = targetEmps.Sum(e => (int)e.observasi.target);

                    int cAct = targetEmps.Sum(e => Math.Min((int)e.coaching.actual, (int)e.coaching.target));
                    int cTgt = targetEmps.Sum(e => (int)e.coaching.target);

                    int p5mAct = targetEmps.Sum(e => Math.Min((int)e.p5m.actual, (int)e.p5m.target));
                    int p5mTgt = targetEmps.Sum(e => (int)e.p5m.target);

                    var compAssignedAp = monthlyActionPlans.Where(a => a.PerusahaanId == comp.PerusahaanId).ToList();
                    int compApTotal = compAssignedAp.Count;
                    int compApClosed = compAssignedAp.Count(a => IsClosedStatus(a.Status));

                    int hC = hazardCounts.TryGetValue(comp.PerusahaanId, out int hcVal) ? hcVal : 0;
                    int hCClosed = closedHazardCounts.TryGetValue(comp.PerusahaanId, out int hccVal) ? hccVal : 0;

                    // Close rate adalah beban pembuat SAP (berdasarkan Hazard & Action Plan yang dibuat perusahaan), persis sesuai di Compliance
                    int compEffectiveTotalAp = compApTotal >= hC && compApTotal > 0 ? compApTotal : hC;
                    int compEffectiveClosedAp = compApTotal >= hC && compApTotal > 0 ? compApClosed : hCClosed;
                    double compCloseRate = compEffectiveTotalAp > 0 ? Math.Round(Math.Min(100.0, (double)compEffectiveClosedAp / compEffectiveTotalAp * 100.0), 1) : 100.0;

                    double mtdRate = totalTarget > 0 ? Math.Min(100.0, Math.Round((double)totalActual / totalTarget * 100.0, 1)) : 0;
                    double hRate = hTgt > 0 ? Math.Min(100.0, Math.Round((double)hAct / hTgt * 100.0, 1)) : -1;
                    double iRate = iTgt > 0 ? Math.Min(100.0, Math.Round((double)iAct / iTgt * 100.0, 1)) : -1;
                    double stRate = stTgt > 0 ? Math.Min(100.0, Math.Round((double)stAct / stTgt * 100.0, 1)) : -1;
                    double oRate = oTgt > 0 ? Math.Min(100.0, Math.Round((double)oAct / oTgt * 100.0, 1)) : -1;
                    double cRate = cTgt > 0 ? Math.Min(100.0, Math.Round((double)cAct / cTgt * 100.0, 1)) : -1;
                    double p5mRate = p5mTgt > 0 ? Math.Min(100.0, Math.Round((double)p5mAct / p5mTgt * 100.0, 1)) : -1;

                    companyStandings.Add(new {
                        CompanyId = comp.PerusahaanId,
                        CompanyName = comp.NamaPerusahaan,
                        PjoName = comp.NamaPjo,
                        EmployeeCount = targetEmps.Count,
                        TotalTarget = totalTarget,
                        TotalActual = totalActual,
                        MtdAchievementRate = mtdRate,
                        MtdHazardRate = hRate,
                        MtdInspeksiRate = iRate,
                        MtdSafetyTalkRate = stRate,
                        MtdObservasiRate = oRate,
                        MtdCoachingRate = cRate,
                        MtdP5mRate = p5mRate,
                        MtdCloseRate = compCloseRate,
                        TotalScore = 0.0
                    });
                }

                int maxTargetAll = companyStandings.Any() ? companyStandings.Max(x => (int)x.TotalTarget) : 1;
                if (maxTargetAll <= 0) maxTargetAll = 1;

                int maxTargetTier1 = companyStandings.Where(x => (int)x.EmployeeCount > 100).Select(x => (int)x.TotalTarget).DefaultIfEmpty(1).Max();
                int maxTargetTier2 = companyStandings.Where(x => (int)x.EmployeeCount >= 21 && (int)x.EmployeeCount <= 100).Select(x => (int)x.TotalTarget).DefaultIfEmpty(1).Max();
                int maxTargetTier3 = companyStandings.Where(x => (int)x.EmployeeCount <= 20).Select(x => (int)x.TotalTarget).DefaultIfEmpty(1).Max();

                if (maxTargetTier1 <= 0) maxTargetTier1 = 1;
                if (maxTargetTier2 <= 0) maxTargetTier2 = 1;
                if (maxTargetTier3 <= 0) maxTargetTier3 = 1;

                bool isCurrentNewPolicy = (selectedYear > 2026) || (selectedYear == 2026 && selectedMonth >= 9);

                var rankedStandings = new List<dynamic>();
                foreach (var x in companyStandings)
                {
                    int empCount = (int)x.EmployeeCount;
                    int effectiveMaxTarget = (mode == "company")
                        ? (empCount > 100 ? maxTargetTier1 : (empCount >= 21 ? maxTargetTier2 : maxTargetTier3))
                        : maxTargetAll;
                    string tierLabel = (mode == "company")
                        ? (empCount > 100 ? "Tier 1 (>100 Skuad)" : (empCount >= 21 ? "Tier 2 (21-100 Skuad)" : "Tier 3 (1-20 Skuad)"))
                        : "Perusahaan Inti";

                    double scorePencapaian = Math.Min(100.0, Math.Max(0.0, (double)x.MtdAchievementRate));
                    double scoreSkalaBeban = (effectiveMaxTarget > 0 && (int)x.TotalTarget > 0)
                        ? ((int)x.TotalTarget >= effectiveMaxTarget ? 100.0 : Math.Min(100.0, Math.Max(0.0, (Math.Log10((int)x.TotalTarget + 1) / Math.Log10(effectiveMaxTarget + 1)) * 100.0)))
                        : 0.0;
                    double scoreCloseRate = (double)x.MtdCloseRate;
                    int cIdStanding = (int)x.CompanyId;
                    double scoreKualitas = (compQualityStats.TryGetValue(cIdStanding, out var cQ) && cQ.TotalRated > 0)
                        ? cQ.ScoreKualitas
                        : ((int)x.TotalActual > 0 ? 100.0 : 0.0);

                    double wClose = isCurrentNewPolicy ? 0.30 : 0.40;
                    double wKualitas = 0.25;
                    double wCapaian = isCurrentNewPolicy ? 0.35 : 0.20;
                    double wBeban = isCurrentNewPolicy ? 0.10 : 0.15;

                    double ptsClose = Math.Round(scoreCloseRate * wClose, 2);
                    double ptsKualitas = Math.Round(scoreKualitas * wKualitas, 2);
                    double ptsPencapaian = Math.Round(scorePencapaian * wCapaian, 2);
                    double ptsBeban = Math.Round(scoreSkalaBeban * wBeban, 2);

                    double totalScore = ptsClose + ptsKualitas + ptsPencapaian + ptsBeban;

                    rankedStandings.Add(new {
                        CompanyId = x.CompanyId,
                        CompanyName = x.CompanyName,
                        PjoName = x.PjoName,
                        EmployeeCount = x.EmployeeCount,
                        TotalTarget = x.TotalTarget,
                        TotalActual = x.TotalActual,
                        MtdAchievementRate = x.MtdAchievementRate,
                        MtdHazardRate = x.MtdHazardRate,
                        MtdInspeksiRate = x.MtdInspeksiRate,
                        MtdSafetyTalkRate = x.MtdSafetyTalkRate,
                        MtdObservasiRate = x.MtdObservasiRate,
                        MtdCoachingRate = x.MtdCoachingRate,
                        MtdP5mRate = x.MtdP5mRate,
                        MtdCloseRate = x.MtdCloseRate,
                        ScoreCloseRate = Math.Round(scoreCloseRate, 1),
                        ScoreKualitas = Math.Round(scoreKualitas, 1),
                        ScorePencapaian = Math.Round(scorePencapaian, 1),
                        ScoreCapaian = Math.Round(scorePencapaian, 1),
                        ScoreSkalaBeban = Math.Round(scoreSkalaBeban, 1),
                        PtsClose = ptsClose,
                        PtsKualitas = ptsKualitas,
                        PtsPencapaian = ptsPencapaian,
                        PtsCapaian = ptsPencapaian,
                        PtsBeban = ptsBeban,
                        WeightClose = (int)(wClose * 100),
                        WeightKualitas = (int)(wKualitas * 100),
                        WeightCapaian = (int)(wCapaian * 100),
                        WeightBeban = (int)(wBeban * 100),
                        TotalScore = Math.Round(totalScore, 2),
                        MaxTargetAll = maxTargetAll,
                        MaxTargetDept = effectiveMaxTarget,
                        MaxTargetTier = effectiveMaxTarget,
                        TierLabel = tierLabel
                    });
                }
                companyStandings = rankedStandings;

                employeesData = allEmployees
                    .Where(e => isAdmin || (isSafetyRole && allowedCompanyIds.Contains((int)e.companyId)) || (int)e.companyId == resolvedCompanyId)
                    .ToList();
            }
            else
            {
                bool includeNonTarget = !string.Equals(targetFilter, "target", StringComparison.OrdinalIgnoreCase);
                var rawEmployees = await GetEmployeesComplianceData(selectedCompany.PerusahaanId, null, selectedYear, selectedMonth, effectiveParentScope, includeNonTarget: includeNonTarget);
                employeesData = rawEmployees;

                var targetEmployees = rawEmployees.Where(e => (bool)e.isTargetSap).ToList();

                var monthlyActionPlans = await GetMonthlyActionPlansAsync(selectedYear, selectedMonth);

                var rawDeptListExcel = targetEmployees
                    .GroupBy(e => (string)e.departmentName)
                    .Select(g => {
                        int employeeCount = g.Count();
                        
                        int totalTarget = g.Sum(e => (int)e.mtdTotalTarget);
                        int totalActual = g.Sum(e => (int)e.mtdTotalActual);
                        
                        int hAct = g.Sum(e => Math.Min((int)e.hazard.actual, (int)e.hazard.target));
                        int hTgt = g.Sum(e => (int)e.hazard.target);
                        
                        int iAct = g.Sum(e => Math.Min((int)e.inspeksi.actual, (int)e.inspeksi.target));
                        int iTgt = g.Sum(e => (int)e.inspeksi.target);
                        
                        int stAct = g.Sum(e => Math.Min((int)e.safetyTalk.actual, (int)e.safetyTalk.target));
                        int stTgt = g.Sum(e => (int)e.safetyTalk.target);
                        
                        int oAct = g.Sum(e => Math.Min((int)e.observasi.actual, (int)e.observasi.target));
                        int oTgt = g.Sum(e => (int)e.observasi.target);
                        
                        int cAct = g.Sum(e => Math.Min((int)e.coaching.actual, (int)e.coaching.target));
                        int cTgt = g.Sum(e => (int)e.coaching.target);
                        
                        int p5mAct = g.Sum(e => Math.Min((int)e.p5m.actual, (int)e.p5m.target));
                        int p5mTgt = g.Sum(e => (int)e.p5m.target);

                        var deptName = g.Key;
                        var deptAssignedAp = monthlyActionPlans.Where(a =>
                            a.PerusahaanId == selectedCompany.PerusahaanId &&
                            ((!string.IsNullOrEmpty(a.DepartemenPja) && string.Equals(a.DepartemenPja.Trim(), deptName.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                             (!string.IsNullOrEmpty(a.DepartemenPic) && string.Equals(a.DepartemenPic.Trim(), deptName.Trim(), StringComparison.OrdinalIgnoreCase)))
                        ).ToList();

                        int deptEffectiveTotalAp = deptAssignedAp.Count;
                        int deptEffectiveClosedAp = deptAssignedAp.Count(a => IsClosedStatus(a.Status));
                        double deptCloseRate = deptEffectiveTotalAp > 0 ? Math.Round(Math.Min(100.0, (double)deptEffectiveClosedAp / deptEffectiveTotalAp * 100.0), 1) : 100.0;
                        
                        double mtdRate = totalTarget > 0 ? Math.Min(100.0, Math.Round((double)totalActual / totalTarget * 100.0, 1)) : 0;
                        double hRate = hTgt > 0 ? Math.Min(100.0, Math.Round((double)hAct / hTgt * 100.0, 1)) : -1;
                        double iRate = iTgt > 0 ? Math.Min(100.0, Math.Round((double)iAct / iTgt * 100.0, 1)) : -1;
                        double stRate = stTgt > 0 ? Math.Min(100.0, Math.Round((double)stAct / stTgt * 100.0, 1)) : -1;
                        double oRate = oTgt > 0 ? Math.Min(100.0, Math.Round((double)oAct / oTgt * 100.0, 1)) : -1;
                        double cRate = cTgt > 0 ? Math.Min(100.0, Math.Round((double)cAct / cTgt * 100.0, 1)) : -1;
                        double p5mRate = p5mTgt > 0 ? Math.Min(100.0, Math.Round((double)p5mAct / p5mTgt * 100.0, 1)) : -1;

                        return new {
                            DeptName = deptName,
                            EmployeeCount = employeeCount,
                            TotalTarget = totalTarget,
                            TotalActual = totalActual,
                            MtdRate = mtdRate,
                            HRate = hRate,
                            IRate = iRate,
                            StRate = stRate,
                            ORate = oRate,
                            CRate = cRate,
                            P5mRate = p5mRate,
                            DeptCloseRate = deptCloseRate,
                            HAct = hAct, HTgt = hTgt,
                            IAct = iAct, ITgt = iTgt,
                            StAct = stAct, StTgt = stTgt,
                            OAct = oAct, OTgt = oTgt,
                            CAct = cAct, CTgt = cTgt,
                            P5mAct = p5mAct, P5mTgt = p5mTgt,
                            ApTotal = deptEffectiveTotalAp,
                            ApClosed = deptEffectiveClosedAp
                        };
                    })
                    .ToList();

                int maxDeptTargetExcel = rawDeptListExcel.Any() ? rawDeptListExcel.Max(d => d.TotalTarget) : 1;
                if (maxDeptTargetExcel <= 0) maxDeptTargetExcel = 1;

                deptAchievements = rawDeptListExcel.Select(d => {
                    double scoreClose = Math.Min(100.0, Math.Max(0.0, d.DeptCloseRate));
                    string dDeptKey = (d.DeptName ?? "").Trim();
                    double scoreKualitas = (deptQualityStats.TryGetValue(dDeptKey, out var dQ) && dQ.TotalRated > 0)
                        ? dQ.ScoreKualitas
                        : (d.TotalActual > 0 ? 100.0 : 0.0);
                    double scoreCapaian = Math.Min(100.0, Math.Max(0.0, d.MtdRate));
                    double scoreBeban = (d.TotalTarget > 0 && maxDeptTargetExcel > 0)
                        ? (d.TotalTarget >= maxDeptTargetExcel ? 100.0 : Math.Min(100.0, Math.Max(0.0, (Math.Log10(d.TotalTarget + 1) / Math.Log10(maxDeptTargetExcel + 1)) * 100.0)))
                        : 0.0;

                    double ptsClose = Math.Round(scoreClose * 0.30, 2);
                    double ptsKualitas = Math.Round(scoreKualitas * 0.25, 2);
                    double ptsCapaian = Math.Round(scoreCapaian * 0.35, 2);
                    double ptsBeban = Math.Round(scoreBeban * 0.10, 2);
                    double totalScore = Math.Round(ptsClose + ptsKualitas + ptsCapaian + ptsBeban, 2);

                    return new DepartmentAchievementViewModel
                    {
                        DepartmentName = d.DeptName ?? "",
                        EmployeeCount = d.EmployeeCount,
                        TotalTarget = d.TotalTarget,
                        TotalActual = d.TotalActual,
                        MtdAchievementRate = d.MtdRate,
                        MtdHazardRate = d.HRate,
                        MtdInspeksiRate = d.IRate,
                        MtdSafetyTalkRate = d.StRate,
                        MtdObservasiRate = d.ORate,
                        MtdCoachingRate = d.CRate,
                        MtdP5mRate = d.P5mRate,
                        MtdCloseRate = d.DeptCloseRate,
                        ScoreCloseRate = Math.Round(scoreClose, 1),
                        ScoreKualitas = Math.Round(scoreKualitas, 1),
                        ScoreCapaian = Math.Round(scoreCapaian, 1),
                        ScoreSkalaBeban = Math.Round(scoreBeban, 1),
                        PtsClose = ptsClose,
                        PtsKualitas = ptsKualitas,
                        PtsCapaian = ptsCapaian,
                        PtsBeban = ptsBeban,
                        TotalScore = totalScore,
                        MaxTargetDept = maxDeptTargetExcel,
                        HazardActual = d.HAct, HazardTarget = d.HTgt,
                        InspeksiActual = d.IAct, InspeksiTarget = d.ITgt,
                        SafetyTalkActual = d.StAct, SafetyTalkTarget = d.StTgt,
                        ObservasiActual = d.OAct, ObservasiTarget = d.OTgt,
                        CoachingActual = d.CAct, CoachingTarget = d.CTgt,
                        P5mActual = d.P5mAct, P5mTarget = d.P5mTgt,
                        ApTotal = d.ApTotal, ApClosed = d.ApClosed
                    };
                })
                .OrderBy(d => d.TotalTarget == 0 ? 1 : 0)
                .ThenByDescending(d => d.TotalScore)
                .ThenByDescending(d => d.MtdCloseRate)
                .ThenByDescending(d => d.MtdAchievementRate)
                .ToList();
            }

            if (!string.IsNullOrEmpty(departmentName))
            {
                employeesData = employeesData
                    .Where(e => string.Equals((string)e.departmentName, departmentName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (string.Equals(targetFilter, "nontarget_pengawas", StringComparison.OrdinalIgnoreCase))
            {
                employeesData = employeesData.Where(e => (bool)e.isPotentialSupervisorNonSap).ToList();
            }
            else if (string.Equals(targetFilter, "nontarget_active", StringComparison.OrdinalIgnoreCase))
            {
                employeesData = employeesData.Where(e => (bool)e.isNonTarget && (bool)e.isActivelyReporting).ToList();
            }
            else if (string.Equals(targetFilter, "nontarget", StringComparison.OrdinalIgnoreCase))
            {
                employeesData = employeesData.Where(e => (bool)e.isNonTarget).ToList();
            }
            else if (string.Equals(targetFilter, "all", StringComparison.OrdinalIgnoreCase))
            {
                // keep all
            }
            else // default "target"
            {
                employeesData = employeesData.Where(e => (bool)e.isTargetSap).ToList();
            }

            int maxTargetPlayerExcel = employeesData
                .Where(e => (bool)e.isTargetSap)
                .Select(e => (int)e.mtdTotalTarget)
                .DefaultIfEmpty(1)
                .Max();
            if (maxTargetPlayerExcel <= 0) maxTargetPlayerExcel = 1;

            var sorted = employeesData
                .Select(e => {
                    int empTarget = (int)e.mtdTotalTarget;
                    int empActual = (int)e.mtdTotalActual;
                    string dept = (string)e.departmentName ?? "";

                    double closeRate = (double)e.closeRate;
                    double complianceRate = (double)e.complianceRate;
                    string eNik = ((string)e.nik ?? "").Trim();
                    double scoreCloseRate = Math.Min(100.0, Math.Max(0.0, closeRate));
                    double scoreKualitas = (nikQualityStats.TryGetValue(eNik, out var empQ) && empQ.TotalRated > 0)
                        ? empQ.ScoreKualitas
                        : (empActual > 0 ? 100.0 : 0.0);
                    double scoreCapaian = Math.Min(100.0, Math.Max(0.0, complianceRate));
                    double scoreSkalaBeban = (empTarget > 0 && maxTargetPlayerExcel > 0)
                        ? Math.Min(100.0, Math.Max(0.0, ((double)empTarget / maxTargetPlayerExcel) * 100.0))
                        : ((bool)e.isActivelyReporting ? 100.0 : 0.0);

                    double ptsClose = Math.Round(scoreCloseRate * 0.30, 2);
                    double ptsKualitas = Math.Round(scoreKualitas * 0.25, 2);
                    double ptsCapaian = Math.Round(scoreCapaian * 0.35, 2);
                    double ptsBeban = Math.Round(scoreSkalaBeban * 0.10, 2);
                    double totalScore = Math.Round(ptsClose + ptsKualitas + ptsCapaian + ptsBeban, 2);

                    string empCompName = "";
                    try {
                        empCompName = (string)e.companyName ?? "";
                    } catch { }
                    if (string.IsNullOrEmpty(empCompName))
                    {
                        try {
                            int eCid = (int)e.companyId;
                            empCompName = allCompanies.FirstOrDefault(c => c.PerusahaanId == eCid)?.NamaPerusahaan ?? "";
                        } catch { }
                    }
                    if (string.IsNullOrEmpty(empCompName))
                    {
                        empCompName = selectedCompany.NamaPerusahaan ?? "";
                    }

                    return new {
                        name = (string)e.karyawanName,
                        nik = (string)e.nik,
                        companyName = empCompName,
                        departmentName = (string)e.departmentName,
                        jabatanName = (string)e.jabatanName,
                        isTargetSap = (bool)e.isTargetSap,
                        isNonTarget = (bool)e.isNonTarget,
                        isActivelyReporting = (bool)e.isActivelyReporting,
                        totalActualAll = (int)e.totalActualAll,
                        complianceRate = complianceRate,
                        closeRate = closeRate,
                        crCreatorScore = (double)(e.crCreatorScore ?? 100.0),
                        crPicScore = (double)(e.crPicScore ?? 100.0),
                        crCreatedTotal = (int)(e.crCreatedTotal ?? 0),
                        crCreatedClosedFull = (int)(e.crCreatedClosedFull ?? 0),
                        crCreatedClosedSelf = (int)(e.crCreatedClosedSelf ?? 0),
                        crCreatedOpen = (int)(e.crCreatedOpen ?? 0),
                        crAssignedTotal = (int)(e.crAssignedTotal ?? 0),
                        crAssignedClosed = (int)(e.crAssignedClosed ?? 0),
                        scoreCloseRate = Math.Round(scoreCloseRate, 1),
                        scoreKualitas = Math.Round(scoreKualitas, 1),
                        scoreCapaian = Math.Round(scoreCapaian, 1),
                        scoreSkalaBeban = Math.Round(scoreSkalaBeban, 1),
                        ptsClose = ptsClose,
                        ptsKualitas = ptsKualitas,
                        ptsCapaian = ptsCapaian,
                        ptsBeban = ptsBeban,
                        totalScore = totalScore,
                        maxTargetPlayer = maxTargetPlayerExcel,
                        mtdTotalTarget = empTarget,
                        mtdTotalActual = empActual,
                        onsiteDays = (int)e.onsiteDays,
                        hasRoster = (bool)e.hasRoster,
                        isOneSync = (bool)(e.isOneSync ?? false),
                        targetCompletionTime = (DateTime?)e.targetCompletionTime,
                        lastReportTime = (DateTime?)e.lastReportTime,
                        completionOrLastReportTime = (DateTime?)e.completionOrLastReportTime,
                        completionTimeStr = (string?)e.completionTimeStr,
                        isTargetCompleted = (bool)(e.isTargetCompleted ?? false),
                        hazard = new { actual = (int)e.hazard.actual, target = (int)e.hazard.target },
                        inspeksi = new { actual = (int)e.inspeksi.actual, target = (int)e.inspeksi.target },
                        safetyTalk = new { actual = (int)e.safetyTalk.actual, target = (int)e.safetyTalk.target },
                        observasi = new { actual = (int)e.observasi.actual, target = (int)e.observasi.target },
                        coaching = new { actual = (int)e.coaching.actual, target = (int)e.coaching.target },
                        p5m = new { actual = (int)e.p5m.actual, target = (int)e.p5m.target }
                    };
                })
                .OrderBy(e => (e.mtdTotalTarget == 0 && !e.isActivelyReporting) ? 1 : 0)
                .ThenByDescending(e => (double)e.totalScore) // Penempatan ranking perkaryawan mengacu pada Skor PTS (konsisten dengan Klasemen Perusahaan & Departemen)
                .ThenByDescending(e => (double)e.complianceRate)
                .ThenByDescending(e => (double)e.closeRate)
                .ThenBy(e => (DateTime)(e.completionOrLastReportTime ?? DateTime.MaxValue)) // Jika nilai sama: ambil yang tercepat tuntas/lapor di bulan berjalan
                .ThenByDescending(e => (int)e.totalActualAll) // Nilai tambah: keaktifan terus membuat laporan safety riil saat skor & waktu sama
                .ThenByDescending(e => (int)(e.hazard.actual + e.inspeksi.actual + e.safetyTalk.actual + e.observasi.actual + e.coaching.actual + e.p5m.actual))
                .ToList();

            using (var workbook = new XLWorkbook())
            {
                // ==========================================
                // SHEET 1: KLASEMEN KLUB / PERUSAHAAN
                // ==========================================
                string standingsSheetName = (mode == "company" || mode == "core") ? "Klasemen Perusahaan" : "Klasemen Klub Departemen";
                var wsStandings = workbook.Worksheets.Add(standingsSheetName);
                wsStandings.ShowGridLines = true;

                // Header info
                wsStandings.Cell(1, 1).Value = "LAPORAN KLASEMEN SAFETY ACCOUNTABILITY PROGRAM (SAP)";
                wsStandings.Cell(1, 1).Style.Font.Bold = true;
                wsStandings.Cell(1, 1).Style.Font.FontSize = 14;
                wsStandings.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                wsStandings.Cell(2, 1).Value = $"PERIODE: {periodFormatted}";
                wsStandings.Cell(2, 1).Style.Font.Bold = true;
                wsStandings.Cell(2, 1).Style.Font.FontSize = 11;
                wsStandings.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                wsStandings.Cell(3, 1).Value = $"Perusahaan: {selectedCompany.NamaPerusahaan}";
                wsStandings.Cell(3, 1).Style.Font.Bold = true;
                wsStandings.Cell(3, 1).Style.Font.FontSize = 10;

                wsStandings.Cell(4, 1).Value = $"Kategori: {modeLabel} | Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                wsStandings.Cell(4, 1).Style.Font.Italic = true;
                wsStandings.Cell(4, 1).Style.Font.FontSize = 9;
                wsStandings.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                wsStandings.Cell(5, 1).Value = "Formula Skor PTS: (50% × Close Rate) + (25% × Kualitas AI) + (15% × Capaian SAP) + (10% × Skala Beban)";
                wsStandings.Cell(5, 1).Style.Font.Italic = true;
                wsStandings.Cell(5, 1).Style.Font.FontSize = 9;
                wsStandings.Cell(5, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");
                wsStandings.Cell(5, 1).Style.Font.Bold = true;

                string clubHeader = (mode == "company" || mode == "core") ? "Klub (Perusahaan)" : "Klub (Departemen)";
                bool isCompanyMode = (mode == "company");
                string[] stdHeaders;
                if (isCompanyMode)
                {
                    stdHeaders = new[] {
                        "Pos", "Divisi / Tier", clubHeader, "Skuad (Orang)", "Total Target", "PTS (Skor Total)",
                        "Close Rate (%)", "PTS Close (50%)",
                        "Kualitas AI (%)", "PTS Kualitas (25%)",
                        "Capaian SAP (%)", "PTS Capaian (15%)",
                        "Skala Beban (%)", "PTS Beban (10%)",
                        "Hazard (%)", "Inspeksi (%)", "Safety Talk (%)", "Observasi (%)", "Coaching (%)", "P5M (%) *"
                    };
                }
                else
                {
                    stdHeaders = new[] {
                        "Pos", clubHeader, "Skuad (Orang)", "Total Target", "PTS (Skor Total)",
                        "Close Rate (%)", "PTS Close (50%)",
                        "Kualitas AI (%)", "PTS Kualitas (25%)",
                        "Capaian SAP (%)", "PTS Capaian (15%)",
                        "Skala Beban (%)", "PTS Beban (10%)",
                        "Hazard (%)", "Inspeksi (%)", "Safety Talk (%)", "Observasi (%)", "Coaching (%)", "P5M (%) *"
                    };
                }

                int ptsColIdx = isCompanyMode ? 5 : 4;
                int closeColIdx = isCompanyMode ? 6 : 5;
                int kualColIdx = isCompanyMode ? 8 : 7;
                int capColIdx = isCompanyMode ? 10 : 9;
                int bebanColIdx = isCompanyMode ? 12 : 11;
                int p5mColIdx = isCompanyMode ? 19 : 18;

                for (int i = 0; i < stdHeaders.Length; i++)
                {
                    var cell = wsStandings.Cell(6, i + 1);
                    cell.Value = stdHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                    if (i == ptsColIdx)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a"); // PTS Dark Slate
                    else if (i == closeColIdx || i == closeColIdx + 1)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46"); // Emerald Close Rate
                    else if (i == kualColIdx || i == kualColIdx + 1)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#5b21b6"); // Purple Kualitas
                    else if (i == capColIdx || i == capColIdx + 1)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8"); // Royal Blue Capaian
                    else if (i == bebanColIdx || i == bebanColIdx + 1)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#c2410c"); // Orange Skala Beban
                    else if (i == p5mColIdx)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#78350f"); // Amber P5M
                    else if (i > bebanColIdx + 1)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#334155"); // Slate KPI
                    else
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a"); // Navy Info

                    cell.Style.Font.FontColor = XLColor.White;
                }
                wsStandings.Row(6).Height = 28;

                int sRow = 7;
                int sRank = 1;

                void SetRateCell(IXLCell cell, double rate)
                {
                    if (rate < 0)
                    {
                        cell.Value = "N/A";
                        cell.Style.Font.FontColor = XLColor.FromHtml("#64748b");
                    }
                    else
                    {
                        cell.Value = rate;
                        cell.Style.NumberFormat.Format = "0.0\"%\"";
                        if (rate >= 80) cell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                        else if (rate >= 40) cell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");
                        else cell.Style.Font.FontColor = XLColor.FromHtml("#000000");
                    }
                }

                int totalStandingsCols = isCompanyMode ? 20 : 19;

                if (mode == "company" || mode == "core")
                {
                    var sortedCompanyStandings = companyStandings
                        .Where(x => (int)x.TotalTarget > 0)
                        .OrderByDescending(x => (double)x.TotalScore)
                        .ThenByDescending(x => (double)x.MtdCloseRate)
                        .ThenByDescending(x => (double)x.MtdAchievementRate)
                        .ToList();

                    foreach (var comp in sortedCompanyStandings)
                    {
                        int col = 1;
                        wsStandings.Cell(sRow, col++).Value = sRank;
                        if (isCompanyMode)
                        {
                            int empCount = (int)comp.EmployeeCount;
                            string tierName = empCount > 100 ? "Tier 1 (>100)" : (empCount >= 21 ? "Tier 2 (21-100)" : "Tier 3 (1-20)");
                            wsStandings.Cell(sRow, col++).Value = tierName;
                        }
                        wsStandings.Cell(sRow, col++).Value = (string)comp.CompanyName;
                        wsStandings.Cell(sRow, col++).Value = (int)comp.EmployeeCount;
                        wsStandings.Cell(sRow, col++).Value = (int)comp.TotalTarget;

                        // PTS (Skor Total)
                        wsStandings.Cell(sRow, col).Value = (double)comp.TotalScore;
                        wsStandings.Cell(sRow, col).Style.NumberFormat.Format = "0.00";
                        wsStandings.Cell(sRow, col++).Style.Font.Bold = true;

                        // 4 Pilar:
                        // 1. Close Rate & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.ScoreCloseRate);
                        var cPtsClose = wsStandings.Cell(sRow, col++);
                        cPtsClose.Value = (double)comp.PtsClose;
                        cPtsClose.Style.NumberFormat.Format = "0.00";

                        // 2. Kualitas AI & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.ScoreKualitas);
                        var cPtsKual = wsStandings.Cell(sRow, col++);
                        cPtsKual.Value = (double)comp.PtsKualitas;
                        cPtsKual.Style.NumberFormat.Format = "0.00";

                        // 3. Capaian SAP & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.ScorePencapaian);
                        var cPtsCap = wsStandings.Cell(sRow, col++);
                        cPtsCap.Value = (double)comp.PtsPencapaian;
                        cPtsCap.Style.NumberFormat.Format = "0.00";

                        // 4. Skala Beban & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.ScoreSkalaBeban);
                        var cPtsBeban = wsStandings.Cell(sRow, col++);
                        cPtsBeban.Value = (double)comp.PtsBeban;
                        cPtsBeban.Style.NumberFormat.Format = "0.00";

                        // KPI Program Breakdown
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.MtdHazardRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.MtdInspeksiRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.MtdSafetyTalkRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.MtdObservasiRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.MtdCoachingRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), (double)comp.MtdP5mRate);

                        // Alignments
                        wsStandings.Cell(sRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        if (isCompanyMode)
                        {
                            wsStandings.Cell(sRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // Divisi / Tier
                            wsStandings.Cell(sRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left; // Klub
                            wsStandings.Cell(sRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // Skuad
                            wsStandings.Cell(sRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // Target
                            wsStandings.Cell(sRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right; // PTS
                            for (int c = 7; c <= totalStandingsCols; c++)
                            {
                                wsStandings.Cell(sRow, c).Style.Alignment.Horizontal = (c % 2 == 0 && c <= 14) ? XLAlignmentHorizontalValues.Right : XLAlignmentHorizontalValues.Center;
                            }
                        }
                        else
                        {
                            wsStandings.Cell(sRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left; // Klub
                            wsStandings.Cell(sRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // Skuad
                            wsStandings.Cell(sRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // Target
                            wsStandings.Cell(sRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right; // PTS
                            for (int c = 6; c <= totalStandingsCols; c++)
                            {
                                wsStandings.Cell(sRow, c).Style.Alignment.Horizontal = (c % 2 == 1 && c <= 13) ? XLAlignmentHorizontalValues.Right : XLAlignmentHorizontalValues.Center;
                            }
                        }

                        var sRowRange = wsStandings.Range(sRow, 1, sRow, totalStandingsCols);
                        sRowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                        sRowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                        sRowRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                        sRowRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");

                        double achRate = (double)comp.MtdAchievementRate;
                        int totTgt = (int)comp.TotalTarget;
                        if (sRank == 1) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fef08a");
                        else if (sRank == 2) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
                        else if (sRank == 3) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#ffedd5");
                        else if (totTgt > 0 && achRate == 0) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");
                        else if (sRow % 2 == 0) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                        sRow++;
                        sRank++;
                    }
                }
                else
                {
                    var sortedDept = deptAchievements
                        .Where(d => d.TotalTarget > 0)
                        .OrderBy(d => d.TotalTarget == 0 ? 1 : 0)
                        .ThenByDescending(d => d.MtdAchievementRate)
                        .ThenByDescending(d => d.TotalActual)
                        .ThenByDescending(d => d.TotalScore)
                        .ToList();

                    foreach (var dept in sortedDept)
                    {
                        int col = 1;
                        wsStandings.Cell(sRow, col++).Value = sRank;
                        wsStandings.Cell(sRow, col++).Value = dept.DepartmentName;
                        wsStandings.Cell(sRow, col++).Value = dept.EmployeeCount;
                        wsStandings.Cell(sRow, col++).Value = dept.TotalTarget;

                        // PTS (Skor Total)
                        wsStandings.Cell(sRow, col).Value = dept.TotalScore;
                        wsStandings.Cell(sRow, col).Style.NumberFormat.Format = "0.00";
                        wsStandings.Cell(sRow, col++).Style.Font.Bold = true;

                        // 4 Pilar:
                        // 1. Close Rate & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.ScoreCloseRate);
                        var cPtsClose = wsStandings.Cell(sRow, col++);
                        cPtsClose.Value = dept.PtsClose;
                        cPtsClose.Style.NumberFormat.Format = "0.00";

                        // 2. Kualitas AI & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.ScoreKualitas);
                        var cPtsKual = wsStandings.Cell(sRow, col++);
                        cPtsKual.Value = dept.PtsKualitas;
                        cPtsKual.Style.NumberFormat.Format = "0.00";

                        // 3. Capaian SAP & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.ScoreCapaian);
                        var cPtsCap = wsStandings.Cell(sRow, col++);
                        cPtsCap.Value = dept.PtsCapaian;
                        cPtsCap.Style.NumberFormat.Format = "0.00";

                        // 4. Skala Beban & PTS
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.ScoreSkalaBeban);
                        var cPtsBeban = wsStandings.Cell(sRow, col++);
                        cPtsBeban.Value = dept.PtsBeban;
                        cPtsBeban.Style.NumberFormat.Format = "0.00";

                        // KPI Program Breakdown
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.MtdHazardRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.MtdInspeksiRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.MtdSafetyTalkRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.MtdObservasiRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.MtdCoachingRate);
                        SetRateCell(wsStandings.Cell(sRow, col++), dept.MtdP5mRate);

                        // Alignments
                        wsStandings.Cell(sRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsStandings.Cell(sRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                        wsStandings.Cell(sRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsStandings.Cell(sRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsStandings.Cell(sRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                        for (int c = 6; c <= totalStandingsCols; c++)
                        {
                            wsStandings.Cell(sRow, c).Style.Alignment.Horizontal = (c % 2 == 1 && c <= 13) ? XLAlignmentHorizontalValues.Right : XLAlignmentHorizontalValues.Center;
                        }

                        var sRowRange = wsStandings.Range(sRow, 1, sRow, totalStandingsCols);
                        sRowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                        sRowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                        sRowRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                        sRowRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");

                        if (sRank == 1) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fef08a");
                        else if (sRank == 2) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
                        else if (sRank == 3) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#ffedd5");
                        else if (dept.TotalTarget > 0 && dept.MtdAchievementRate == 0) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");
                        else if (sRow % 2 == 0) sRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                        sRow++;
                        sRank++;
                    }
                }

                wsStandings.SheetView.FreezeRows(6);
                if (sRow > 7)
                {
                    wsStandings.Range(6, 1, sRow - 1, totalStandingsCols).Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                    wsStandings.Range(6, 1, sRow - 1, totalStandingsCols).Style.Border.OutsideBorderColor = XLColor.FromHtml("#0f172a");
                }
                wsStandings.Columns().AdjustToContents();
                foreach (var col in wsStandings.ColumnsUsed())
                {
                    if (col.Width < 12) col.Width = 12;
                }

                // ==========================================
                // SHEET 2: DETAIL SKUAD PEMAIN K3
                // ==========================================
                var wsSquad = workbook.Worksheets.Add("Skuad Pemain K3");
                wsSquad.ShowGridLines = true;
                
                // Add header info
                wsSquad.Cell(1, 1).Value = "LAPORAN KLASEMEN SKUAD KEPATUHAN PEMAIN SAP";
                wsSquad.Cell(1, 1).Style.Font.Bold = true;
                wsSquad.Cell(1, 1).Style.Font.FontSize = 14;
                wsSquad.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                wsSquad.Cell(2, 1).Value = $"PERIODE: {periodFormatted}";
                wsSquad.Cell(2, 1).Style.Font.Bold = true;
                wsSquad.Cell(2, 1).Style.Font.FontSize = 11;
                wsSquad.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                string deptFilterText = !string.IsNullOrEmpty(departmentName) ? $" | Filter Departemen: {departmentName}" : "";
                wsSquad.Cell(3, 1).Value = $"Perusahaan: {selectedCompany.NamaPerusahaan}{deptFilterText}";
                wsSquad.Cell(3, 1).Style.Font.Bold = true;
                wsSquad.Cell(3, 1).Style.Font.FontSize = 10;

                string targetFilterLabel = targetFilter == "nontarget_pengawas" ? "Pengawas Non-SAP (Target Nol)" : (targetFilter == "nontarget_active" ? "Non-Target Aktif SAP" : (targetFilter == "all" ? "Semua Karyawan (+ Non-Target)" : (targetFilter == "nontarget" ? "Non-Target SAP" : "Hanya Target SAP")));
                wsSquad.Cell(4, 1).Value = $"Kategori: {modeLabel} | Filter Target: {targetFilterLabel} | Total Pemain: {sorted.Count} Orang | Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                wsSquad.Cell(4, 1).Style.Font.Italic = true;
                wsSquad.Cell(4, 1).Style.Font.FontSize = 9;
                wsSquad.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                wsSquad.Cell(5, 1).Value = "Formula Skor PTS: (50% × Close Rate) + (25% × Kualitas AI) + (15% × Capaian SAP) + (10% × Skala Beban Departemen [Target / Max Dept])";
                wsSquad.Cell(5, 1).Style.Font.Italic = true;
                wsSquad.Cell(5, 1).Style.Font.FontSize = 9;
                wsSquad.Cell(5, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");
                wsSquad.Cell(5, 1).Style.Font.Bold = true;

                // Setup Table Headers (Komprehensif dengan Perusahaan jika multi-company)
                bool hasCompColInSquad = (mode == "company" || mode == "core");
                List<string> squadHeadersList = new List<string> { "Peringkat", "Periode" };
                if (hasCompColInSquad) squadHeadersList.Add("Perusahaan");
                squadHeadersList.AddRange(new[] {
                    "Nama Karyawan", "NIK", "Departemen", "Jabatan", "Kategori SAP", "Status Roster",
                    "Total Skor PTS (%)",
                    "Close Rate (%)", "Poin Close Rate (50%)",
                    "Kualitas AI (%)", "Poin Kualitas (25%)",
                    "Capaian SAP (%)", "Poin Capaian (15%)",
                    "Skala Beban (%)", "Poin Beban (10%)",
                    "Target MTD",
                    "Hazard Actual", "Hazard Target",
                    "Inspeksi Actual", "Inspeksi Target",
                    "Safety Talk Actual", "Safety Talk Target",
                    "Observasi Actual", "Observasi Target",
                    "Coaching Actual", "Coaching Target",
                    "P5M Actual *", "P5M Target"
                });
                string[] squadHeaders = squadHeadersList.ToArray();
                int squadOffset = (hasCompColInSquad ? 1 : 0) + 1;

                for (int i = 0; i < squadHeaders.Length; i++)
                {
                    var cell = wsSquad.Cell(6, i + 1);
                    cell.Value = squadHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                    if (i == 7 + squadOffset) // Total Skor PTS
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a"); // Dark Slate
                    else if (i == 8 + squadOffset || i == 9 + squadOffset) // Close Rate & Poin
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46"); // Emerald
                    else if (i == 10 + squadOffset || i == 11 + squadOffset) // Kualitas & Poin
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#5b21b6"); // Purple
                    else if (i == 12 + squadOffset || i == 13 + squadOffset) // Capaian SAP & Poin
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8"); // Royal Blue
                    else if (i >= 14 + squadOffset && i <= 16 + squadOffset) // Skala Beban, Poin & Target MTD
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#c2410c"); // Orange/Amber
                    else if (i >= 27 + squadOffset) // P5M
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#78350f"); // Brown
                    else if (i >= 17 + squadOffset) // Hazard s/d Coaching
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#334155"); // Slate
                    else
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a"); // Navy

                    cell.Style.Font.FontColor = XLColor.White;
                }
                wsSquad.Row(6).Height = 28;

                int totalSquadCols = squadHeaders.Length;
                int row = 7;
                int rank = 1;
                foreach (var emp in sorted)
                {
                    int col = 1;
                    wsSquad.Cell(row, col++).Value = rank;
                    wsSquad.Cell(row, col++).Value = periodFormatted;
                    if (hasCompColInSquad)
                    {
                        wsSquad.Cell(row, col++).Value = emp.companyName;
                    }
                    wsSquad.Cell(row, col++).Value = emp.name;
                    wsSquad.Cell(row, col++).Value = emp.nik;
                    wsSquad.Cell(row, col++).Value = emp.departmentName;
                    wsSquad.Cell(row, col++).Value = emp.jabatanName;
                    wsSquad.Cell(row, col++).Value = emp.isTargetSap ? "Target SAP" : (emp.isActivelyReporting ? "Non-Target (Aktif)" : "Non-Target");
                    wsSquad.Cell(row, col++).Value = emp.hasRoster ? $"{emp.onsiteDays} Hari Onsite" : "Belum Roster";
                    
                    // Col Total Skor PTS
                    var totalScoreCell = wsSquad.Cell(row, col++);
                    totalScoreCell.Value = emp.totalScore;
                    totalScoreCell.Style.NumberFormat.Format = "0.0\"%\"";
                    totalScoreCell.Style.Font.Bold = true;
                    if (emp.totalScore >= 80)
                        totalScoreCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a"); // Green
                    else if (emp.totalScore >= 50)
                        totalScoreCell.Style.Font.FontColor = XLColor.FromHtml("#2563eb"); // Blue
                    else
                        totalScoreCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626"); // Red

                    // Close Rate
                    var crCell = wsSquad.Cell(row, col++);
                    SetRateCell(crCell, emp.scoreCloseRate);
                    var ptsCloseCell = wsSquad.Cell(row, col++);
                    ptsCloseCell.Value = emp.ptsClose;
                    ptsCloseCell.Style.NumberFormat.Format = "0.00";

                    // Kualitas AI
                    var qualCell = wsSquad.Cell(row, col++);
                    SetRateCell(qualCell, emp.scoreKualitas);
                    var ptsQualCell = wsSquad.Cell(row, col++);
                    ptsQualCell.Value = emp.ptsKualitas;
                    ptsQualCell.Style.NumberFormat.Format = "0.00";

                    // Capaian SAP
                    var compCell = wsSquad.Cell(row, col++);
                    SetRateCell(compCell, emp.scoreCapaian);
                    var ptsCapCell = wsSquad.Cell(row, col++);
                    ptsCapCell.Value = emp.ptsCapaian;
                    ptsCapCell.Style.NumberFormat.Format = "0.00";

                    // Skala Beban & Target MTD
                    var bebanCell = wsSquad.Cell(row, col++);
                    SetRateCell(bebanCell, emp.scoreSkalaBeban);
                    var ptsBebanCell = wsSquad.Cell(row, col++);
                    ptsBebanCell.Value = emp.ptsBeban;
                    ptsBebanCell.Style.NumberFormat.Format = "0.00";
                    var tgtCell = wsSquad.Cell(row, col++);
                    tgtCell.Value = emp.mtdTotalTarget;
                    tgtCell.Style.NumberFormat.Format = "#,##0";
                    tgtCell.Style.Font.Bold = true;

                    // Rincian Aktual & Target Tiap Program
                    wsSquad.Cell(row, col++).Value = emp.hazard.actual;
                    wsSquad.Cell(row, col++).Value = emp.hazard.target;
                    
                    wsSquad.Cell(row, col++).Value = emp.inspeksi.actual;
                    wsSquad.Cell(row, col++).Value = emp.inspeksi.target;

                    wsSquad.Cell(row, col++).Value = emp.safetyTalk.actual;
                    wsSquad.Cell(row, col++).Value = emp.safetyTalk.target;

                    wsSquad.Cell(row, col++).Value = emp.observasi.actual;
                    wsSquad.Cell(row, col++).Value = emp.observasi.target;

                    wsSquad.Cell(row, col++).Value = emp.coaching.actual;
                    wsSquad.Cell(row, col++).Value = emp.coaching.target;

                    wsSquad.Cell(row, col++).Value = emp.p5m.actual;
                    wsSquad.Cell(row, col++).Value = emp.p5m.target;

                    // Alignments
                    wsSquad.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    int aCol = 2;
                    if (hasCompColInSquad)
                    {
                        wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    }
                    wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left; // Nama
                    wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // NIK
                    wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left; // Dept
                    wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left; // Jabatan
                    wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // Kategori
                    wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; // Roster
                    wsSquad.Cell(row, aCol++).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right; // Skor PTS

                    int colStartRates = 9 + squadOffset;
                    int colEndRates = 17 + squadOffset;
                    for (int c = colStartRates; c <= colEndRates; c++)
                    {
                        wsSquad.Cell(row, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    }

                    int colStartKpi = 18 + squadOffset;
                    int colEndKpi = 29 + squadOffset;
                    for (int c = colStartKpi; c <= colEndKpi; c++)
                    {
                        wsSquad.Cell(row, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSquad.Cell(row, c).Style.NumberFormat.Format = "#,##0";
                        if ((c - squadOffset) % 2 == 0) // Actual columns
                        {
                            wsSquad.Cell(row, c).Style.Font.Bold = true;
                        }
                    }

                    // Border styling
                    var rowRange = wsSquad.Range(row, 1, row, totalSquadCols);
                    rowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rowRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rowRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");

                    // Highlight top 3 (Champions Zone) with Gold, Silver, Bronze, else Zebra striping
                    if (rank == 1)
                        rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fef08a"); // Gold
                    else if (rank == 2)
                        rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0"); // Silver
                    else if (rank == 3)
                        rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#ffedd5"); // Bronze
                    else if (emp.mtdTotalTarget > 0 && emp.complianceRate == 0)
                    {
                        // Red Zone: Has target but no achievement
                        rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2"); // Light red
                        int nameColIdx = hasCompColInSquad ? 3 : 2;
                        wsSquad.Cell(row, nameColIdx).Style.Font.FontColor = XLColor.FromHtml("#b91c1c"); // Dark red name
                    }
                    else
                    {
                        // Zebra striping for others
                        if (row % 2 == 0)
                            rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");
                        else
                            rowRange.Style.Fill.BackgroundColor = XLColor.White;
                    }

                    row++;
                    rank++;
                }

                // Freeze Header Row
                wsSquad.SheetView.FreezeRows(6);
                
                // Add thick outer border to the entire table
                if (row > 7)
                {
                    wsSquad.Range(6, 1, row - 1, totalSquadCols).Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                    wsSquad.Range(6, 1, row - 1, totalSquadCols).Style.Border.OutsideBorderColor = XLColor.FromHtml("#0f172a");
                }

                // Auto fit columns
                wsSquad.Columns().AdjustToContents();
                foreach (var col in wsSquad.ColumnsUsed())
                {
                    if (col.Width < 12) col.Width = 12;
                }

                using (var stream = new MemoryStream())
                {
                    workbook.SaveAs(stream);
                    var content = stream.ToArray();
                    string safeCompName = string.Concat((selectedCompany.NamaPerusahaan ?? "Company").Split(Path.GetInvalidFileNameChars())).Replace(" ", "_");
                    string safeDeptName = string.IsNullOrEmpty(departmentName) ? "" : $"_{string.Concat(departmentName.Split(Path.GetInvalidFileNameChars())).Replace(" ", "_")}";
                    string fileName = $"Laporan_League_SAP_{safeCompName}{safeDeptName}_{monthName}_{selectedYear}.xlsx";
                    return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
                }
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetPeriodicAnalyticsData(
            int? companyId = null,
            string? departmentName = null,
            int? startYear = null,
            int? startMonth = null,
            int? endYear = null,
            int? endMonth = null,
            string targetFilter = "target",
            int? parentId = null)
        {
            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var today = DateTime.Today;
            int sYear = startYear ?? today.Year;
            int sMonth = startMonth ?? 1;
            int eYear = endYear ?? today.Year;
            int eMonth = endMonth ?? today.Month;

            sMonth = Math.Clamp(sMonth, 1, 12);
            eMonth = Math.Clamp(eMonth, 1, 12);

            var startDate = new DateTime(sYear, sMonth, 1);
            var endDate = new DateTime(eYear, eMonth, 1);
            if (startDate > endDate)
            {
                var temp = startDate;
                startDate = endDate;
                endDate = temp;
                sYear = startDate.Year;
                sMonth = startDate.Month;
                eYear = endDate.Year;
                eMonth = endDate.Month;
            }

            int totalMonthsSpan = ((eYear - sYear) * 12) + (eMonth - sMonth) + 1;
            if (totalMonthsSpan > 24)
            {
                endDate = startDate.AddMonths(23);
                eYear = endDate.Year;
                eMonth = endDate.Month;
            }

            string[] monthNames = { "", "Januari", "Februari", "Maret", "April", "Mei", "Juni", "Juli", "Agustus", "September", "Oktober", "November", "Desember" };
            string[] shortMonthNames = { "", "Jan", "Feb", "Mar", "Apr", "Mei", "Jun", "Jul", "Agt", "Sep", "Okt", "Nov", "Des" };

            var periodMonths = new List<(int Year, int Month, string Label, string ShortLabel)>();
            var cursor = startDate;
            while (cursor <= endDate)
            {
                periodMonths.Add((cursor.Year, cursor.Month, $"{monthNames[cursor.Month]} {cursor.Year}", $"{shortMonthNames[cursor.Month]} {cursor.Year}"));
                cursor = cursor.AddMonths(1);
            }

            string periodTitle = periodMonths.Count == 1 
                ? periodMonths[0].Label.ToUpper() 
                : $"{periodMonths.First().Label.ToUpper()} S/D {periodMonths.Last().Label.ToUpper()} ({periodMonths.Count} BULAN)";

            var (resolvedCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var allCompanies = await _context.Perusahaans.Where(p => p.StatusAktif).OrderBy(p => p.NamaPerusahaan).ToListAsync();
            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isOwnerRole = string.Equals(roleClaim, "Owner", StringComparison.OrdinalIgnoreCase);
            var userCompanyStr = User.FindFirst("CompanyId")?.Value;
            int? loggedInUserCompanyId = int.TryParse(userCompanyStr, out int parsedCid) && parsedCid > 0 ? parsedCid : resolvedCompanyId;
            var isTopCompany = loggedInUserCompanyId.HasValue && loggedInUserCompanyId.Value == 1;
            var isAdmin = User.IsInRole("Admin") || isOwnerRole || isTopCompany;

            List<PerusahaanView> allowedCompanies;
            if (isAdmin)
            {
                allowedCompanies = allCompanies.Where(p => !ExcludedCompanies.IsExcluded(p.PerusahaanId)).ToList();
            }
            else
            {
                allowedCompanies = allCompanies
                    .Where(p => allowedCompanyIds.Contains(p.PerusahaanId) && !ExcludedCompanies.IsExcluded(p.PerusahaanId))
                    .ToList();
            }

            if (allowedCompanies == null || !allowedCompanies.Any())
            {
                return Json(new { success = false, message = "Akses perusahaan tidak ditemukan." });
            }

            int defaultCompanyId = isAdmin ? 1 : (loggedInUserCompanyId ?? (allowedCompanies.Any() ? allowedCompanies.First().PerusahaanId : 1));
            int selectedCompanyId = companyId ?? defaultCompanyId;
            if (!isAdmin && !allowedCompanyIds.Contains(selectedCompanyId))
            {
                selectedCompanyId = defaultCompanyId;
            }

            var selectedCompany = allCompanies.FirstOrDefault(c => c.PerusahaanId == selectedCompanyId) ?? allowedCompanies.First();

            int? effectiveParentScope = null;
            if (!isAdmin)
            {
                if (loggedInUserCompanyId.HasValue && selectedCompanyId != loggedInUserCompanyId.Value)
                {
                    effectiveParentScope = loggedInUserCompanyId.Value;
                }
            }
            else
            {
                if (parentId.HasValue && parentId.Value > 0)
                {
                    effectiveParentScope = parentId.Value;
                }
            }

            bool includeNonTarget = !string.Equals(targetFilter, "target", StringComparison.OrdinalIgnoreCase);

            var monthlyEmployeeLogs = new List<(int Year, int Month, string MonthLabel, string ShortLabel, dynamic Emp)>();
            var monthlyDeptSummaries = new List<(int Year, int Month, string MonthLabel, string DeptName, int Skuad, int Target, int Actual, double CapaianRate, double CloseRate)>();

            foreach (var (mYear, mMonth, mLabel, mShort) in periodMonths)
            {
                var rawEmps = await GetEmployeesComplianceData(selectedCompany.PerusahaanId, null, mYear, mMonth, effectiveParentScope, includeNonTarget: includeNonTarget);
                
                List<dynamic> filteredEmps;
                if (string.Equals(targetFilter, "nontarget_pengawas", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isPotentialSupervisorNonSap).ToList();
                }
                else if (string.Equals(targetFilter, "nontarget_active", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isNonTarget && (bool)e.isActivelyReporting).ToList();
                }
                else if (string.Equals(targetFilter, "nontarget", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isNonTarget).ToList();
                }
                else if (string.Equals(targetFilter, "all", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps;
                }
                else
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isTargetSap).ToList();
                }

                if (!string.IsNullOrEmpty(departmentName))
                {
                    filteredEmps = filteredEmps
                        .Where(e => string.Equals((string)e.departmentName, departmentName, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                foreach (var emp in filteredEmps)
                {
                    monthlyEmployeeLogs.Add((mYear, mMonth, mLabel, mShort, emp));
                }

                var monthlyActionPlans = await GetMonthlyActionPlansAsync(mYear, mMonth);
                var deptGroups = filteredEmps.GroupBy(e => (string)e.departmentName ?? "General");
                foreach (var dg in deptGroups)
                {
                    string dName = dg.Key;
                    int dSkuad = dg.Count();
                    int dTarget = dg.Sum(e => (int)e.mtdTotalTarget);
                    int dActual = dg.Sum(e => (int)e.mtdTotalActual);
                    double dCapaian = dTarget > 0 ? Math.Min(100.0, Math.Round((double)dActual / dTarget * 100.0, 1)) : (dActual > 0 ? 100.0 : 0.0);

                    var deptAssignedAp = monthlyActionPlans.Where(a =>
                        a.PerusahaanId == selectedCompany.PerusahaanId &&
                        ((!string.IsNullOrEmpty(a.DepartemenPja) && string.Equals(a.DepartemenPja.Trim(), dName.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                         (!string.IsNullOrEmpty(a.DepartemenPic) && string.Equals(a.DepartemenPic.Trim(), dName.Trim(), StringComparison.OrdinalIgnoreCase)))
                    ).ToList();

                    int dApTotal = deptAssignedAp.Count;
                    int dApClosed = deptAssignedAp.Count(a => IsClosedStatus(a.Status));
                    double dCloseRate = dApTotal > 0 ? Math.Round(Math.Min(100.0, (double)dApClosed / dApTotal * 100.0), 1) : 100.0;

                    monthlyDeptSummaries.Add((mYear, mMonth, mLabel, dName, dSkuad, dTarget, dActual, dCapaian, dCloseRate));
                }
            }

            // Cumulative Employee summaries
            var employeeCumulative = monthlyEmployeeLogs
                .GroupBy(x => (string)x.Emp.nik)
                .Select(g => {
                    var first = g.First().Emp;
                    string nik = g.Key;
                    string name = (string)first.karyawanName;
                    string dept = (string)first.departmentName;
                    string jabatan = (string)first.jabatanName;
                    bool isTargetSap = (bool)first.isTargetSap;
                    bool isNonTarget = (bool)first.isNonTarget;
                    bool isActivelyReporting = g.Any(x => (bool)x.Emp.isActivelyReporting);

                    int totalTargetPeriod = g.Sum(x => (int)x.Emp.mtdTotalTarget);
                    int totalActualPeriod = g.Sum(x => (int)x.Emp.mtdTotalActual);
                    int totalActualAll = g.Sum(x => (int)x.Emp.totalActualAll);

                    int hAct = g.Sum(x => (int)x.Emp.hazard.actual);
                    int iAct = g.Sum(x => (int)x.Emp.inspeksi.actual);
                    int stAct = g.Sum(x => (int)x.Emp.safetyTalk.actual);
                    int oAct = g.Sum(x => (int)x.Emp.observasi.actual);
                    int cAct = g.Sum(x => (int)x.Emp.coaching.actual);
                    int p5mAct = g.Sum(x => (int)x.Emp.p5m.actual);

                    double avgCapaian = totalTargetPeriod > 0 
                        ? Math.Min(100.0, Math.Round((double)totalActualPeriod / totalTargetPeriod * 100.0, 1))
                        : (totalActualAll > 0 ? 100.0 : 0.0);

                    double avgCloseRate = g.Any() ? Math.Round(g.Average(x => (double)x.Emp.closeRate), 1) : 100.0;

                    var monthlyProgression = periodMonths.Select(pm => {
                        var log = g.FirstOrDefault(x => x.Year == pm.Year && x.Month == pm.Month);
                        if (log.Emp != null)
                        {
                            return new {
                                monthLabel = pm.ShortLabel,
                                actual = (int)log.Emp.mtdTotalActual,
                                target = (int)log.Emp.mtdTotalTarget,
                                capaian = (double)log.Emp.complianceRate,
                                closeRate = (double)log.Emp.closeRate
                            };
                        }
                        return new {
                            monthLabel = pm.ShortLabel,
                            actual = 0,
                            target = 0,
                            capaian = 0.0,
                            closeRate = 100.0
                        };
                    }).ToList();

                    return new {
                        nik,
                        name,
                        dept,
                        jabatan,
                        isTargetSap,
                        totalTargetPeriod,
                        totalActualPeriod,
                        avgCapaian,
                        avgCloseRate,
                        hAct, iAct, stAct, oAct, cAct, p5mAct,
                        monthlyProgression
                    };
                })
                .ToList();

            var allDeptNames = monthlyDeptSummaries.Select(d => d.DeptName).Distinct().OrderBy(d => d).ToList();
            var deptTrends = allDeptNames.Select(dName => {
                var dSummaries = monthlyDeptSummaries.Where(x => string.Equals(x.DeptName, dName, StringComparison.OrdinalIgnoreCase)).ToList();
                int skuad = dSummaries.Any() ? dSummaries.Max(x => x.Skuad) : 0;
                int totalTgt = dSummaries.Sum(x => x.Target);
                int totalAct = dSummaries.Sum(x => x.Actual);
                double avgCapaian = totalTgt > 0 ? Math.Min(100.0, Math.Round((double)totalAct / totalTgt * 100.0, 1)) : 0.0;
                double avgCloseRate = dSummaries.Any() ? Math.Round(dSummaries.Average(x => x.CloseRate), 1) : 100.0;

                var monthlyCapaian = periodMonths.Select(pm => {
                    var m = dSummaries.FirstOrDefault(x => x.Year == pm.Year && x.Month == pm.Month);
                    return m.Year > 0 ? m.CapaianRate : 0.0;
                }).ToList();

                var monthlyActual = periodMonths.Select(pm => {
                    var m = dSummaries.FirstOrDefault(x => x.Year == pm.Year && x.Month == pm.Month);
                    return m.Year > 0 ? m.Actual : 0;
                }).ToList();

                var monthlyTarget = periodMonths.Select(pm => {
                    var m = dSummaries.FirstOrDefault(x => x.Year == pm.Year && x.Month == pm.Month);
                    return m.Year > 0 ? m.Target : 0;
                }).ToList();

                var monthlyCloseRate = periodMonths.Select(pm => {
                    var m = dSummaries.FirstOrDefault(x => x.Year == pm.Year && x.Month == pm.Month);
                    return m.Year > 0 ? m.CloseRate : 100.0;
                }).ToList();

                return new {
                    deptName = dName,
                    skuad,
                    totalTarget = totalTgt,
                    totalActual = totalAct,
                    avgCapaian,
                    avgCloseRate,
                    monthlyCapaian,
                    monthlyActual,
                    monthlyTarget,
                    monthlyCloseRate
                };
            }).OrderByDescending(d => d.avgCapaian).ThenByDescending(d => d.totalActual).ToList();

            var pillarTrends = periodMonths.Select(pm => {
                var mLogs = monthlyEmployeeLogs.Where(x => x.Year == pm.Year && x.Month == pm.Month).ToList();
                int h = mLogs.Sum(x => (int)x.Emp.hazard.actual);
                int i = mLogs.Sum(x => (int)x.Emp.inspeksi.actual);
                int st = mLogs.Sum(x => (int)x.Emp.safetyTalk.actual);
                int o = mLogs.Sum(x => (int)x.Emp.observasi.actual);
                int c = mLogs.Sum(x => (int)x.Emp.coaching.actual);
                int p5m = mLogs.Sum(x => (int)x.Emp.p5m.actual);
                int tot = h + i + st + o + c + p5m;
                return new {
                    monthLabel = pm.ShortLabel,
                    hazard = h,
                    inspeksi = i,
                    safetyTalk = st,
                    observasi = o,
                    coaching = c,
                    p5m,
                    total = tot
                };
            }).ToList();

            var topEmployees = employeeCumulative
                .OrderByDescending(e => e.avgCapaian >= 100.0 ? 1 : 0)
                .ThenByDescending(e => e.avgCapaian)
                .ThenByDescending(e => e.totalActualPeriod)
                .Take(12)
                .Select(e => new {
                    nik = e.nik,
                    name = e.name,
                    dept = e.dept,
                    jabatan = e.jabatan,
                    totalActual = e.totalActualPeriod,
                    totalTarget = e.totalTargetPeriod,
                    avgCapaian = e.avgCapaian,
                    avgCloseRate = e.avgCloseRate,
                    hazard = e.hAct,
                    inspeksi = e.iAct,
                    safetyTalk = e.stAct,
                    observasi = e.oAct,
                    coaching = e.cAct,
                    p5m = e.p5mAct
                })
                .ToList();

            var bottomEmployees = employeeCumulative
                .Where(e => e.totalTargetPeriod > 0 && e.avgCapaian < 40.0)
                .OrderBy(e => e.avgCapaian)
                .ThenBy(e => e.totalActualPeriod)
                .Take(10)
                .Select(e => new {
                    nik = e.nik,
                    name = e.name,
                    dept = e.dept,
                    jabatan = e.jabatan,
                    totalActual = e.totalActualPeriod,
                    totalTarget = e.totalTargetPeriod,
                    avgCapaian = e.avgCapaian
                })
                .ToList();

            var employeeList = employeeCumulative
                .OrderBy(e => e.dept)
                .ThenBy(e => e.name)
                .Select(e => new {
                    nik = e.nik,
                    name = e.name,
                    dept = e.dept,
                    jabatan = e.jabatan,
                    avgCapaian = e.avgCapaian,
                    totalActual = e.totalActualPeriod,
                    totalTarget = e.totalTargetPeriod,
                    monthly = e.monthlyProgression
                })
                .ToList();

            int grandTarget = deptTrends.Sum(d => d.totalTarget);
            int grandActual = deptTrends.Sum(d => d.totalActual);
            double grandCapaian = grandTarget > 0 ? Math.Min(100.0, Math.Round((double)grandActual / grandTarget * 100.0, 1)) : 0.0;
            double grandCloseRate = deptTrends.Any() ? Math.Round(deptTrends.Average(d => d.avgCloseRate), 1) : 100.0;

            var summary = new {
                totalSquad = employeeCumulative.Count,
                totalTarget = grandTarget,
                totalActual = grandActual,
                avgCapaian = grandCapaian,
                avgCloseRate = grandCloseRate,
                perfectEmployees = employeeCumulative.Count(e => e.avgCapaian >= 100.0),
                criticalEmployees = employeeCumulative.Count(e => e.totalTargetPeriod > 0 && e.avgCapaian < 40.0),
                departmentCount = deptTrends.Count,
                monthsCount = periodMonths.Count,
                periodTitle,
                companyName = selectedCompany.NamaPerusahaan
            };

            return Json(new {
                success = true,
                periodTitle,
                months = periodMonths.Select(m => m.ShortLabel).ToList(),
                summary,
                deptTrends,
                pillarTrends,
                topEmployees,
                bottomEmployees,
                employeeList
            });
        }

        [HttpGet]
        public async Task<IActionResult> ExportPeriodicDeptReportToExcel(
            int? companyId = null,
            string? departmentName = null,
            int? startYear = null,
            int? startMonth = null,
            int? endYear = null,
            int? endMonth = null,
            string targetFilter = "target",
            int? parentId = null,
            bool splitMonthlySheets = true)
        {
            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var today = DateTime.Today;
            int sYear = startYear ?? today.Year;
            int sMonth = startMonth ?? 1;
            int eYear = endYear ?? today.Year;
            int eMonth = endMonth ?? today.Month;

            // Clamp month ranges
            sMonth = Math.Clamp(sMonth, 1, 12);
            eMonth = Math.Clamp(eMonth, 1, 12);

            var startDate = new DateTime(sYear, sMonth, 1);
            var endDate = new DateTime(eYear, eMonth, 1);
            if (startDate > endDate)
            {
                var temp = startDate;
                startDate = endDate;
                endDate = temp;
                sYear = startDate.Year;
                sMonth = startDate.Month;
                eYear = endDate.Year;
                eMonth = endDate.Month;
            }

            // Cap at 24 months to prevent memory exhaustion
            int totalMonthsSpan = ((eYear - sYear) * 12) + (eMonth - sMonth) + 1;
            if (totalMonthsSpan > 24)
            {
                endDate = startDate.AddMonths(23);
                eYear = endDate.Year;
                eMonth = endDate.Month;
            }

            string[] monthNames = { "", "Januari", "Februari", "Maret", "April", "Mei", "Juni", "Juli", "Agustus", "September", "Oktober", "November", "Desember" };
            
            var periodMonths = new List<(int Year, int Month, string Label)>();
            var cursor = startDate;
            while (cursor <= endDate)
            {
                periodMonths.Add((cursor.Year, cursor.Month, $"{monthNames[cursor.Month]} {cursor.Year}"));
                cursor = cursor.AddMonths(1);
            }

            string periodTitle = periodMonths.Count == 1 
                ? periodMonths[0].Label.ToUpper() 
                : $"{periodMonths.First().Label.ToUpper()} S/D {periodMonths.Last().Label.ToUpper()} ({periodMonths.Count} BULAN)";

            var (resolvedCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var isAdmin = User.IsInRole("Admin");
            var jobTitle = User.FindFirst("JobTitle")?.Value;
            var department = User.FindFirst("Department")?.Value;
            bool isSafetyRole = CheckIsSafetyRole(jobTitle, department, isAdmin);

            var allCompanies = await _context.Perusahaans
                .Where(p => p.StatusAktif)
                .OrderBy(p => p.NamaPerusahaan)
                .ToListAsync();

            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isOwnerRole = string.Equals(roleClaim, "Owner", StringComparison.OrdinalIgnoreCase);
            var userCompanyStr = User.FindFirst("CompanyId")?.Value;
            int? loggedInUserCompanyId = int.TryParse(userCompanyStr, out int parsedCid) && parsedCid > 0 ? parsedCid : resolvedCompanyId;
            var isTopCompany = loggedInUserCompanyId.HasValue && loggedInUserCompanyId.Value == 1;
            bool isTopParent = isAdmin || isOwnerRole || isTopCompany;

            List<PerusahaanView> allowedCompanies;
            if (isTopParent)
            {
                allowedCompanies = allCompanies.Where(p => !ExcludedCompanies.IsExcluded(p.PerusahaanId)).ToList();
            }
            else
            {
                allowedCompanies = allCompanies
                    .Where(p => allowedCompanyIds.Contains(p.PerusahaanId) && !ExcludedCompanies.IsExcluded(p.PerusahaanId))
                    .ToList();
            }

            if (allowedCompanies == null || !allowedCompanies.Any())
            {
                return RedirectToAction("Index", "Home");
            }

            int defaultCompanyId = isTopParent ? 1 : (loggedInUserCompanyId ?? (allowedCompanies.Any() ? allowedCompanies.First().PerusahaanId : 1));
            int selectedCompanyId = companyId ?? defaultCompanyId;
            if (!isTopParent && !allowedCompanyIds.Contains(selectedCompanyId))
            {
                selectedCompanyId = defaultCompanyId;
            }

            var selectedCompany = allCompanies.FirstOrDefault(c => c.PerusahaanId == selectedCompanyId) ?? allowedCompanies.First();

            int? effectiveParentScope = null;
            if (!isTopParent)
            {
                if (loggedInUserCompanyId.HasValue && selectedCompanyId != loggedInUserCompanyId.Value)
                {
                    effectiveParentScope = loggedInUserCompanyId.Value;
                }
            }
            else
            {
                if (parentId.HasValue && parentId.Value > 0)
                {
                    effectiveParentScope = parentId.Value;
                }
            }

            bool includeNonTarget = !string.Equals(targetFilter, "target", StringComparison.OrdinalIgnoreCase);

            var monthlyEmployeeLogs = new List<(int Year, int Month, string MonthLabel, dynamic Emp)>();
            var monthlyDeptSummaries = new List<(int Year, int Month, string MonthLabel, string DeptName, int Skuad, int Target, int Actual, double CapaianRate, double CloseRate, int HazardAct, int HazardTgt, int InspAct, int InspTgt, int StAct, int StTgt, int ObsAct, int ObsTgt, int CoachAct, int CoachTgt, int P5mAct, int P5mTgt)>();

            foreach (var (mYear, mMonth, mLabel) in periodMonths)
            {
                var rawEmps = await GetEmployeesComplianceData(selectedCompany.PerusahaanId, null, mYear, mMonth, effectiveParentScope, includeNonTarget: includeNonTarget);
                
                List<dynamic> filteredEmps;
                if (string.Equals(targetFilter, "nontarget_pengawas", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isPotentialSupervisorNonSap).ToList();
                }
                else if (string.Equals(targetFilter, "nontarget_active", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isNonTarget && (bool)e.isActivelyReporting).ToList();
                }
                else if (string.Equals(targetFilter, "nontarget", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isNonTarget).ToList();
                }
                else if (string.Equals(targetFilter, "all", StringComparison.OrdinalIgnoreCase))
                {
                    filteredEmps = rawEmps;
                }
                else // default "target"
                {
                    filteredEmps = rawEmps.Where(e => (bool)e.isTargetSap).ToList();
                }

                if (!string.IsNullOrEmpty(departmentName))
                {
                    filteredEmps = filteredEmps
                        .Where(e => string.Equals((string)e.departmentName, departmentName, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                foreach (var emp in filteredEmps)
                {
                    monthlyEmployeeLogs.Add((mYear, mMonth, mLabel, emp));
                }

                var monthlyActionPlans = await GetMonthlyActionPlansAsync(mYear, mMonth);
                var deptGroups = filteredEmps.GroupBy(e => (string)e.departmentName ?? "General");
                foreach (var dg in deptGroups)
                {
                    string dName = dg.Key;
                    int dSkuad = dg.Count();
                    int dTarget = dg.Sum(e => (int)e.mtdTotalTarget);
                    int dActual = dg.Sum(e => (int)e.mtdTotalActual);
                    double dCapaian = dTarget > 0 ? Math.Min(100.0, Math.Round((double)dActual / dTarget * 100.0, 1)) : (dActual > 0 ? 100.0 : 0.0);

                    var deptAssignedAp = monthlyActionPlans.Where(a =>
                        a.PerusahaanId == selectedCompany.PerusahaanId &&
                        ((!string.IsNullOrEmpty(a.DepartemenPja) && string.Equals(a.DepartemenPja.Trim(), dName.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                         (!string.IsNullOrEmpty(a.DepartemenPic) && string.Equals(a.DepartemenPic.Trim(), dName.Trim(), StringComparison.OrdinalIgnoreCase)))
                    ).ToList();

                    int dApTotal = deptAssignedAp.Count;
                    int dApClosed = deptAssignedAp.Count(a => IsClosedStatus(a.Status));
                    double dCloseRate = dApTotal > 0 ? Math.Round(Math.Min(100.0, (double)dApClosed / dApTotal * 100.0), 1) : 100.0;

                    int dHazAct = dg.Sum(e => (int)e.hazard.actual);
                    int dHazTgt = dg.Sum(e => (int)e.hazard.target);
                    int dInspAct = dg.Sum(e => (int)e.inspeksi.actual);
                    int dInspTgt = dg.Sum(e => (int)e.inspeksi.target);
                    int dStAct = dg.Sum(e => (int)e.safetyTalk.actual);
                    int dStTgt = dg.Sum(e => (int)e.safetyTalk.target);
                    int dObsAct = dg.Sum(e => (int)e.observasi.actual);
                    int dObsTgt = dg.Sum(e => (int)e.observasi.target);
                    int dCoachAct = dg.Sum(e => (int)e.coaching.actual);
                    int dCoachTgt = dg.Sum(e => (int)e.coaching.target);
                    int dP5mAct = dg.Sum(e => (int)e.p5m.actual);
                    int dP5mTgt = dg.Sum(e => (int)e.p5m.target);

                    monthlyDeptSummaries.Add((mYear, mMonth, mLabel, dName, dSkuad, dTarget, dActual, dCapaian, dCloseRate, dHazAct, dHazTgt, dInspAct, dInspTgt, dStAct, dStTgt, dObsAct, dObsTgt, dCoachAct, dCoachTgt, dP5mAct, dP5mTgt));
                }
            }

            var employeeCumulative = monthlyEmployeeLogs
                .GroupBy(x => (string)x.Emp.nik)
                .Select(g => {
                    var first = g.First().Emp;
                    string nik = g.Key;
                    string name = (string)first.karyawanName;
                    string dept = (string)first.departmentName;
                    string jabatan = (string)first.jabatanName;
                    bool isTargetSap = (bool)first.isTargetSap;
                    bool isNonTarget = (bool)first.isNonTarget;
                    bool isActivelyReporting = g.Any(x => (bool)x.Emp.isActivelyReporting);

                    int activeMonthsCount = g.Count();
                    int totalTargetPeriod = g.Sum(x => (int)x.Emp.mtdTotalTarget);
                    int totalActualPeriod = g.Sum(x => (int)x.Emp.mtdTotalActual);
                    int totalActualAll = g.Sum(x => (int)x.Emp.totalActualAll);
                    int totalOnsiteDays = g.Sum(x => (int)x.Emp.onsiteDays);

                    int hAct = g.Sum(x => (int)x.Emp.hazard.actual);
                    int hTgt = g.Sum(x => (int)x.Emp.hazard.target);
                    int iAct = g.Sum(x => (int)x.Emp.inspeksi.actual);
                    int iTgt = g.Sum(x => (int)x.Emp.inspeksi.target);
                    int stAct = g.Sum(x => (int)x.Emp.safetyTalk.actual);
                    int stTgt = g.Sum(x => (int)x.Emp.safetyTalk.target);
                    int oAct = g.Sum(x => (int)x.Emp.observasi.actual);
                    int oTgt = g.Sum(x => (int)x.Emp.observasi.target);
                    int cAct = g.Sum(x => (int)x.Emp.coaching.actual);
                    int cTgt = g.Sum(x => (int)x.Emp.coaching.target);
                    int p5mAct = g.Sum(x => (int)x.Emp.p5m.actual);
                    int p5mTgt = g.Sum(x => (int)x.Emp.p5m.target);

                    double avgCapaian = totalTargetPeriod > 0 
                        ? Math.Min(100.0, Math.Round((double)totalActualPeriod / totalTargetPeriod * 100.0, 1))
                        : (totalActualAll > 0 ? 100.0 : 0.0);

                    double avgCloseRate = g.Any() ? Math.Round(g.Average(x => (double)x.Emp.closeRate), 1) : 100.0;

                    string statusKepatuhan;
                    if (avgCapaian >= 100.0) statusKepatuhan = "⭐ Juara / Tuntas 100%";
                    else if (avgCapaian >= 80.0) statusKepatuhan = "✅ Patuh (80-99%)";
                    else if (avgCapaian >= 40.0) statusKepatuhan = "⚠️ Sebagian (40-79%)";
                    else statusKepatuhan = "❌ Kritis (<40%)";

                    return new {
                        Nik = nik,
                        Name = name,
                        DepartmentName = dept,
                        JabatanName = jabatan,
                        IsTargetSap = isTargetSap,
                        IsNonTarget = isNonTarget,
                        IsActivelyReporting = isActivelyReporting,
                        ActiveMonthsCount = activeMonthsCount,
                        TotalTargetPeriod = totalTargetPeriod,
                        TotalActualPeriod = totalActualPeriod,
                        TotalActualAll = totalActualAll,
                        TotalOnsiteDays = totalOnsiteDays,
                        AvgCapaian = avgCapaian,
                        AvgCloseRate = avgCloseRate,
                        HazardActual = hAct, HazardTarget = hTgt,
                        InspeksiActual = iAct, InspeksiTarget = iTgt,
                        SafetyTalkActual = stAct, SafetyTalkTarget = stTgt,
                        ObservasiActual = oAct, ObservasiTarget = oTgt,
                        CoachingActual = cAct, CoachingTarget = cTgt,
                        P5mActual = p5mAct, P5mTarget = p5mTgt,
                        StatusKepatuhan = statusKepatuhan
                    };
                })
                .OrderBy(e => e.DepartmentName)
                .ThenByDescending(e => e.AvgCapaian >= 100.0 ? 1 : 0)
                .ThenByDescending(e => e.AvgCapaian)
                .ThenByDescending(e => e.TotalActualPeriod)
                .ToList();

            var deptCumulative = employeeCumulative
                .GroupBy(e => e.DepartmentName)
                .Select(g => {
                    string dName = g.Key;
                    int skuadCount = g.Count();
                    int totalTarget = g.Sum(e => e.TotalTargetPeriod);
                    int totalActual = g.Sum(e => e.TotalActualPeriod);
                    double avgCapaian = totalTarget > 0 ? Math.Min(100.0, Math.Round((double)totalActual / totalTarget * 100.0, 1)) : 0.0;
                    
                    var deptMonthSummaries = monthlyDeptSummaries.Where(m => string.Equals(m.DeptName, dName, StringComparison.OrdinalIgnoreCase)).ToList();
                    double avgCloseRate = deptMonthSummaries.Any() ? Math.Round(deptMonthSummaries.Average(m => m.CloseRate), 1) : 100.0;

                    int hAct = g.Sum(e => e.HazardActual);
                    int hTgt = g.Sum(e => e.HazardTarget);
                    int iAct = g.Sum(e => e.InspeksiActual);
                    int iTgt = g.Sum(e => e.InspeksiTarget);
                    int stAct = g.Sum(e => e.SafetyTalkActual);
                    int stTgt = g.Sum(e => e.SafetyTalkTarget);
                    int oAct = g.Sum(e => e.ObservasiActual);
                    int oTgt = g.Sum(e => e.ObservasiTarget);
                    int cAct = g.Sum(e => e.CoachingActual);
                    int cTgt = g.Sum(e => e.CoachingTarget);
                    int p5mAct = g.Sum(e => e.P5mActual);
                    int p5mTgt = g.Sum(e => e.P5mTarget);

                    string statusDept;
                    if (avgCapaian >= 100.0) statusDept = "🏆 Podium / Sempurna (100%)";
                    else if (avgCapaian >= 80.0) statusDept = "🟢 Zona Hijau / Patuh (80-99%)";
                    else if (avgCapaian >= 40.0) statusDept = "🟡 Zona Kuning / Evaluasi (40-79%)";
                    else statusDept = "🔴 Zona Merah / Kritis (<40%)";

                    return new {
                        DeptName = dName,
                        SkuadCount = skuadCount,
                        TotalTarget = totalTarget,
                        TotalActual = totalActual,
                        AvgCapaian = avgCapaian,
                        AvgCloseRate = avgCloseRate,
                        HazardActual = hAct, HazardTarget = hTgt,
                        InspeksiActual = iAct, InspeksiTarget = iTgt,
                        SafetyTalkActual = stAct, SafetyTalkTarget = stTgt,
                        ObservasiActual = oAct, ObservasiTarget = oTgt,
                        CoachingActual = cAct, CoachingTarget = cTgt,
                        P5mActual = p5mAct, P5mTarget = p5mTgt,
                        StatusDept = statusDept
                    };
                })
                .OrderBy(d => d.TotalTarget == 0 ? 1 : 0)
                .ThenByDescending(d => d.AvgCapaian)
                .ThenByDescending(d => d.TotalActual)
                .ToList();

            int grandTargetAll = deptCumulative.Sum(d => d.TotalTarget);
            int grandActualAll = deptCumulative.Sum(d => d.TotalActual);
            double grandCapaianAll = grandTargetAll > 0 ? Math.Min(100.0, Math.Round((double)grandActualAll / grandTargetAll * 100.0, 1)) : 0.0;
            double grandCloseRateAll = deptCumulative.Any() ? Math.Round(deptCumulative.Average(d => d.AvgCloseRate), 1) : 100.0;
            int perfectEmployeesCount = employeeCumulative.Count(e => e.AvgCapaian >= 100.0);

            using (var workbook = new XLWorkbook())
            {
                // ==============================================================
                // SHEET 1: IKHTISAR EKSEKUTIF (EXECUTIVE SUMMARY DASHBOARD)
                // ==============================================================
                var wsDept = workbook.Worksheets.Add("Ikhtisar Eksekutif");
                wsDept.ShowGridLines = true;

                // Title Block
                wsDept.Cell(1, 1).Value = "LAPORAN EKSEKUTIF KINERJA SAFETY ACCOUNTABILITY PROGRAM (SAP)";
                wsDept.Cell(1, 1).Style.Font.Bold = true;
                wsDept.Cell(1, 1).Style.Font.FontSize = 14;
                wsDept.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                wsDept.Cell(2, 1).Value = $"RENTANG PERIODE: {periodTitle}";
                wsDept.Cell(2, 1).Style.Font.Bold = true;
                wsDept.Cell(2, 1).Style.Font.FontSize = 11;
                wsDept.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                string deptFilterTxt = !string.IsNullOrEmpty(departmentName) ? $" | Filter Departemen: {departmentName}" : " | Filter Departemen: Semua Departemen";
                string targetFilterLbl = targetFilter == "all" ? "Semua Karyawan (+ Non-Target)" : (targetFilter == "nontarget_active" ? "Non-Target Aktif SAP" : "Hanya Target SAP");
                wsDept.Cell(3, 1).Value = $"Perusahaan: {selectedCompany.NamaPerusahaan}{deptFilterTxt} | Filter Target: {targetFilterLbl}";
                wsDept.Cell(3, 1).Style.Font.Bold = true;
                wsDept.Cell(3, 1).Style.Font.FontSize = 10;

                wsDept.Cell(4, 1).Value = $"Total Departemen: {deptCumulative.Count} Klub | Total Karyawan Terdata: {employeeCumulative.Count} Orang | Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                wsDept.Cell(4, 1).Style.Font.Italic = true;
                wsDept.Cell(4, 1).Style.Font.FontSize = 9;
                wsDept.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                // ==============================================================
                // EXECUTIVE KPI SUMMARY CARDS (ROW 6 & 7)
                // ==============================================================
                var kpiDefs = new[] {
                    (Title: "TOTAL SKUAD TERDATA", Value: employeeCumulative.Count.ToString("#,##0"), Sub: $"{deptCumulative.Count} Klub Terdaftar", Color: "#1e3a8a", StartCol: 1, EndCol: 3),
                    (Title: "TOTAL TARGET SAP", Value: grandTargetAll.ToString("#,##0"), Sub: $"{periodMonths.Count} Bulan Kumulatif", Color: "#0f172a", StartCol: 4, EndCol: 6),
                    (Title: "TOTAL REALISASI LAPORAN", Value: grandActualAll.ToString("#,##0"), Sub: "Akumulasi Seluruh Program", Color: "#0369a1", StartCol: 7, EndCol: 9),
                    (Title: "RATA-RATA CAPAIAN", Value: $"{grandCapaianAll:0.0}%", Sub: grandCapaianAll >= 80 ? "Status Hijau / Patuh" : "Perlu Peningkatan", Color: grandCapaianAll >= 80 ? "#15803d" : "#b91c1c", StartCol: 10, EndCol: 12),
                    (Title: "CLOSE RATE ACTION PLAN", Value: $"{grandCloseRateAll:0.0}%", Sub: "Tindak Lanjut Temuan K3", Color: "#047857", StartCol: 13, EndCol: 15),
                    (Title: "KARYAWAN TUNTAS 100%", Value: perfectEmployeesCount.ToString("#,##0"), Sub: $"{(employeeCumulative.Any() ? Math.Round((double)perfectEmployeesCount / employeeCumulative.Count * 100.0, 1) : 0):0.0}% dari Total Skuad", Color: "#b45309", StartCol: 16, EndCol: 19)
                };

                foreach (var kpi in kpiDefs)
                {
                    var rTop = wsDept.Range(6, kpi.StartCol, 6, kpi.EndCol);
                    rTop.Merge();
                    rTop.Value = kpi.Title;
                    rTop.Style.Font.Bold = true;
                    rTop.Style.Font.FontSize = 9;
                    rTop.Style.Font.FontColor = XLColor.White;
                    rTop.Style.Fill.BackgroundColor = XLColor.FromHtml(kpi.Color);
                    rTop.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    rTop.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                    var rVal = wsDept.Range(7, kpi.StartCol, 7, kpi.EndCol);
                    rVal.Merge();
                    rVal.Value = kpi.Value;
                    rVal.Style.Font.Bold = true;
                    rVal.Style.Font.FontSize = 14;
                    rVal.Style.Font.FontColor = XLColor.FromHtml(kpi.Color);
                    rVal.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");
                    rVal.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    rVal.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                    var rSub = wsDept.Range(8, kpi.StartCol, 8, kpi.EndCol);
                    rSub.Merge();
                    rSub.Value = kpi.Sub;
                    rSub.Style.Font.Italic = true;
                    rSub.Style.Font.FontSize = 8.5;
                    rSub.Style.Font.FontColor = XLColor.FromHtml("#64748b");
                    rSub.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");
                    rSub.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    rSub.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                    var fullCard = wsDept.Range(6, kpi.StartCol, 8, kpi.EndCol);
                    fullCard.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                    fullCard.Style.Border.OutsideBorderColor = XLColor.FromHtml(kpi.Color);
                }

                wsDept.Row(6).Height = 20;
                wsDept.Row(7).Height = 24;
                wsDept.Row(8).Height = 16;

                // Section 1: Akumulasi Departemen
                int dRow = 10;
                wsDept.Cell(dRow, 1).Value = "1. KLASEMEN AKUMULASI KINERJA KLUB (DEPARTEMEN)";
                wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                wsDept.Cell(dRow, 1).Style.Font.FontSize = 11;
                wsDept.Cell(dRow, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");
                dRow++;

                string[] deptHeaders = {
                    "Pos", "Klub (Departemen)", "Skuad (Orang)", "Total Target Periode", "Total Realisasi Periode",
                    "Rata-rata Capaian (%)", "Close Rate AP (%)",
                    "Hazard Act", "Hazard Tgt",
                    "Inspeksi Act", "Inspeksi Tgt",
                    "Safety Talk Act", "Safety Talk Tgt",
                    "Observasi Act", "Observasi Tgt",
                    "Coaching Act", "Coaching Tgt",
                    "P5M Act *", "P5M Tgt",
                    "Status Evaluasi Departemen"
                };

                for (int i = 0; i < deptHeaders.Length; i++)
                {
                    var cell = wsDept.Cell(dRow, i + 1);
                    cell.Value = deptHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    cell.Style.Font.FontColor = XLColor.White;

                    if (i == 5) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8"); // Capaian
                    else if (i == 6) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46"); // Close Rate
                    else if (i >= 7 && i <= 18) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#334155"); // Programs
                    else if (i == 19) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a"); // Status
                    else cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a"); // Info
                }
                wsDept.Row(dRow).Height = 28;

                int rankDept = 1;
                dRow++;
                foreach (var d in deptCumulative)
                {
                    int col = 1;
                    wsDept.Cell(dRow, col++).Value = rankDept;
                    wsDept.Cell(dRow, col++).Value = d.DeptName;
                    wsDept.Cell(dRow, col++).Value = d.SkuadCount;
                    
                    var cTgt = wsDept.Cell(dRow, col++);
                    cTgt.Value = d.TotalTarget;
                    cTgt.Style.NumberFormat.Format = "#,##0";
                    cTgt.Style.Font.Bold = true;

                    var cAct = wsDept.Cell(dRow, col++);
                    cAct.Value = d.TotalActual;
                    cAct.Style.NumberFormat.Format = "#,##0";
                    cAct.Style.Font.Bold = true;

                    var cCap = wsDept.Cell(dRow, col++);
                    cCap.Value = d.AvgCapaian / 100.0;
                    cCap.Style.NumberFormat.Format = "0.0%";
                    cCap.Style.Font.Bold = true;
                    if (d.AvgCapaian >= 80) cCap.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (d.AvgCapaian >= 40) cCap.Style.Font.FontColor = XLColor.FromHtml("#dc2626");
                    else cCap.Style.Font.FontColor = XLColor.FromHtml("#000000");

                    var cClose = wsDept.Cell(dRow, col++);
                    cClose.Value = d.AvgCloseRate / 100.0;
                    cClose.Style.NumberFormat.Format = "0.0%";
                    if (d.AvgCloseRate >= 80) cClose.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else cClose.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    wsDept.Cell(dRow, col++).Value = d.HazardActual;
                    wsDept.Cell(dRow, col++).Value = d.HazardTarget;
                    wsDept.Cell(dRow, col++).Value = d.InspeksiActual;
                    wsDept.Cell(dRow, col++).Value = d.InspeksiTarget;
                    wsDept.Cell(dRow, col++).Value = d.SafetyTalkActual;
                    wsDept.Cell(dRow, col++).Value = d.SafetyTalkTarget;
                    wsDept.Cell(dRow, col++).Value = d.ObservasiActual;
                    wsDept.Cell(dRow, col++).Value = d.ObservasiTarget;
                    wsDept.Cell(dRow, col++).Value = d.CoachingActual;
                    wsDept.Cell(dRow, col++).Value = d.CoachingTarget;
                    wsDept.Cell(dRow, col++).Value = d.P5mActual;
                    wsDept.Cell(dRow, col++).Value = d.P5mTarget;

                    var cStat = wsDept.Cell(dRow, col++);
                    cStat.Value = d.StatusDept;
                    cStat.Style.Font.Bold = true;

                    wsDept.Cell(dRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsDept.Cell(dRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsDept.Cell(dRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsDept.Cell(dRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsDept.Cell(dRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsDept.Cell(dRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsDept.Cell(dRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    for (int c = 8; c <= 19; c++)
                    {
                        wsDept.Cell(dRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsDept.Cell(dRow, c).Style.NumberFormat.Format = "#,##0";
                    }
                    wsDept.Cell(dRow, 20).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;

                    var dRange = wsDept.Range(dRow, 1, dRow, deptHeaders.Length);
                    dRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    dRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    dRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    dRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");

                    if (rankDept == 1) dRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fef08a");
                    else if (rankDept == 2) dRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
                    else if (rankDept == 3) dRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#ffedd5");
                    else if (d.TotalTarget > 0 && d.AvgCapaian == 0) dRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");
                    else if (dRow % 2 == 0) dRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    dRow++;
                    rankDept++;
                }

                // Table 2: Matriks Tren Capaian (%) Bulan ke Bulan
                dRow += 2;
                wsDept.Cell(dRow, 1).Value = "2. MATRIKS TREN CAPAIAN (%) DEPARTEMEN BULAN KE BULAN";
                wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                wsDept.Cell(dRow, 1).Style.Font.FontSize = 11;
                wsDept.Cell(dRow, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");
                dRow++;

                int t2StartCol = 1;
                wsDept.Cell(dRow, t2StartCol).Value = "Klub (Departemen)";
                wsDept.Cell(dRow, t2StartCol).Style.Font.Bold = true;
                wsDept.Cell(dRow, t2StartCol).Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                wsDept.Cell(dRow, t2StartCol).Style.Font.FontColor = XLColor.White;
                wsDept.Cell(dRow, t2StartCol).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;

                for (int m = 0; m < periodMonths.Count; m++)
                {
                    var cell = wsDept.Cell(dRow, t2StartCol + 1 + m);
                    cell.Value = periodMonths[m].Label;
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }

                int avgColIdx = t2StartCol + 1 + periodMonths.Count;
                var avgHeader = wsDept.Cell(dRow, avgColIdx);
                avgHeader.Value = "Rata-rata Periode (%)";
                avgHeader.Style.Font.Bold = true;
                avgHeader.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8");
                avgHeader.Style.Font.FontColor = XLColor.White;
                avgHeader.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                wsDept.Row(dRow).Height = 24;
                dRow++;

                foreach (var d in deptCumulative)
                {
                    wsDept.Cell(dRow, 1).Value = d.DeptName;
                    wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                    wsDept.Cell(dRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;

                    for (int m = 0; m < periodMonths.Count; m++)
                    {
                        var (pYear, pMonth, _) = periodMonths[m];
                        var summary = monthlyDeptSummaries.FirstOrDefault(x => x.Year == pYear && x.Month == pMonth && string.Equals(x.DeptName, d.DeptName, StringComparison.OrdinalIgnoreCase));
                        var cell = wsDept.Cell(dRow, 2 + m);
                        if (summary.Year > 0)
                        {
                            cell.Value = summary.CapaianRate / 100.0;
                            cell.Style.NumberFormat.Format = "0.0%";
                            if (summary.CapaianRate >= 80) cell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                            else if (summary.CapaianRate >= 40) cell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");
                            else cell.Style.Font.FontColor = XLColor.FromHtml("#000000");
                        }
                        else
                        {
                            cell.Value = "-";
                            cell.Style.Font.FontColor = XLColor.FromHtml("#94a3b8");
                        }
                        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    }

                    var cAvg = wsDept.Cell(dRow, avgColIdx);
                    cAvg.Value = d.AvgCapaian / 100.0;
                    cAvg.Style.NumberFormat.Format = "0.0%";
                    cAvg.Style.Font.Bold = true;
                    cAvg.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    if (d.AvgCapaian >= 80) cAvg.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (d.AvgCapaian >= 40) cAvg.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    var tRange = wsDept.Range(dRow, 1, dRow, avgColIdx);
                    tRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    tRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    tRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    tRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (dRow % 2 == 0) tRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    dRow++;
                }

                // Table 3: Matriks Tren Close Rate Action Plan (%) Bulan ke Bulan
                dRow += 2;
                wsDept.Cell(dRow, 1).Value = "3. MATRIKS TREN CLOSE RATE ACTION PLAN (%) BULAN KE BULAN";
                wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                wsDept.Cell(dRow, 1).Style.Font.FontSize = 11;
                wsDept.Cell(dRow, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");
                dRow++;

                wsDept.Cell(dRow, 1).Value = "Klub (Departemen)";
                wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                wsDept.Cell(dRow, 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46");
                wsDept.Cell(dRow, 1).Style.Font.FontColor = XLColor.White;

                for (int m = 0; m < periodMonths.Count; m++)
                {
                    var cell = wsDept.Cell(dRow, 2 + m);
                    cell.Value = periodMonths[m].Label;
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }

                var crAvgHeader = wsDept.Cell(dRow, avgColIdx);
                crAvgHeader.Value = "Rata-rata Close Rate (%)";
                crAvgHeader.Style.Font.Bold = true;
                crAvgHeader.Style.Fill.BackgroundColor = XLColor.FromHtml("#047857");
                crAvgHeader.Style.Font.FontColor = XLColor.White;
                crAvgHeader.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                wsDept.Row(dRow).Height = 24;
                dRow++;

                foreach (var d in deptCumulative)
                {
                    wsDept.Cell(dRow, 1).Value = d.DeptName;
                    wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                    wsDept.Cell(dRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;

                    for (int m = 0; m < periodMonths.Count; m++)
                    {
                        var (pYear, pMonth, _) = periodMonths[m];
                        var summary = monthlyDeptSummaries.FirstOrDefault(x => x.Year == pYear && x.Month == pMonth && string.Equals(x.DeptName, d.DeptName, StringComparison.OrdinalIgnoreCase));
                        var cell = wsDept.Cell(dRow, 2 + m);
                        if (summary.Year > 0)
                        {
                            cell.Value = summary.CloseRate / 100.0;
                            cell.Style.NumberFormat.Format = "0.0%";
                            if (summary.CloseRate >= 80) cell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                            else cell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");
                        }
                        else
                        {
                            cell.Value = "-";
                            cell.Style.Font.FontColor = XLColor.FromHtml("#94a3b8");
                        }
                        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    }

                    var cAvg = wsDept.Cell(dRow, avgColIdx);
                    cAvg.Value = d.AvgCloseRate / 100.0;
                    cAvg.Style.NumberFormat.Format = "0.0%";
                    cAvg.Style.Font.Bold = true;
                    cAvg.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    if (d.AvgCloseRate >= 80) cAvg.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else cAvg.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    var tRange = wsDept.Range(dRow, 1, dRow, avgColIdx);
                    tRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    tRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    tRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    tRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (dRow % 2 == 0) tRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    dRow++;
                }

                // Table 4: Rekapitulasi Realisasi 5 Pilar SAP Lintas Periode
                dRow += 2;
                wsDept.Cell(dRow, 1).Value = "4. REKAPITULASI REALISASI 5 PILAR SAP LINTAS PERIODE";
                wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                wsDept.Cell(dRow, 1).Style.Font.FontSize = 11;
                wsDept.Cell(dRow, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");
                dRow++;

                string[] pilarHeaders = { "Periode Bulan", "Hazard Report", "Inspeksi K3", "Safety Talk", "Observasi K3", "Coaching K3", "P5M *", "Total Realisasi SAP" };
                for (int i = 0; i < pilarHeaders.Length; i++)
                {
                    var cell = wsDept.Cell(dRow, i + 1);
                    cell.Value = pilarHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml(i == pilarHeaders.Length - 1 ? "#0f172a" : "#1e40af");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }
                wsDept.Row(dRow).Height = 24;
                dRow++;

                foreach (var (mYear, mMonth, mLabel) in periodMonths)
                {
                    var mLogs = monthlyEmployeeLogs.Where(x => x.Year == mYear && x.Month == mMonth).ToList();
                    int h = mLogs.Sum(x => (int)x.Emp.hazard.actual);
                    int i = mLogs.Sum(x => (int)x.Emp.inspeksi.actual);
                    int st = mLogs.Sum(x => (int)x.Emp.safetyTalk.actual);
                    int o = mLogs.Sum(x => (int)x.Emp.observasi.actual);
                    int c = mLogs.Sum(x => (int)x.Emp.coaching.actual);
                    int p = mLogs.Sum(x => (int)x.Emp.p5m.actual);
                    int tot = h + i + st + o + c + p;

                    wsDept.Cell(dRow, 1).Value = mLabel;
                    wsDept.Cell(dRow, 1).Style.Font.Bold = true;
                    wsDept.Cell(dRow, 2).Value = h;
                    wsDept.Cell(dRow, 3).Value = i;
                    wsDept.Cell(dRow, 4).Value = st;
                    wsDept.Cell(dRow, 5).Value = o;
                    wsDept.Cell(dRow, 6).Value = c;
                    wsDept.Cell(dRow, 7).Value = p;
                    wsDept.Cell(dRow, 8).Value = tot;
                    wsDept.Cell(dRow, 8).Style.Font.Bold = true;

                    for (int col = 2; col <= 8; col++)
                    {
                        wsDept.Cell(dRow, col).Style.NumberFormat.Format = "#,##0";
                        wsDept.Cell(dRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    }

                    var pRange = wsDept.Range(dRow, 1, dRow, pilarHeaders.Length);
                    pRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    pRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    pRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    pRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (dRow % 2 == 0) pRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    dRow++;
                }

                wsDept.SheetView.FreezeRows(11);
                wsDept.Columns().AdjustToContents();
                foreach (var c in wsDept.ColumnsUsed()) if (c.Width < 12) c.Width = 12;

                // ==============================================================
                // SHEET 2: DETAIL PENCAPAIAN KARYAWAN (KUMULATIF PERIODE)
                // ==============================================================
                var wsEmp = workbook.Worksheets.Add("Kumulatif Karyawan");
                wsEmp.ShowGridLines = true;

                // Title Block
                wsEmp.Cell(1, 1).Value = "LAPORAN AKUMULASI PENCAPAIAN KARYAWAN - RENTANG PERIODE";
                wsEmp.Cell(1, 1).Style.Font.Bold = true;
                wsEmp.Cell(1, 1).Style.Font.FontSize = 14;
                wsEmp.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                wsEmp.Cell(2, 1).Value = $"PERIODE: {periodTitle}";
                wsEmp.Cell(2, 1).Style.Font.Bold = true;
                wsEmp.Cell(2, 1).Style.Font.FontSize = 11;
                wsEmp.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                wsEmp.Cell(3, 1).Value = $"Perusahaan: {selectedCompany.NamaPerusahaan}{deptFilterTxt} | Filter Target: {targetFilterLbl} | Total Skuad: {employeeCumulative.Count} Orang";
                wsEmp.Cell(3, 1).Style.Font.Bold = true;
                wsEmp.Cell(3, 1).Style.Font.FontSize = 10;

                wsEmp.Cell(4, 1).Value = $"Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB | Data diurutkan per Departemen lalu Capaian Tertinggi";
                wsEmp.Cell(4, 1).Style.Font.Italic = true;
                wsEmp.Cell(4, 1).Style.Font.FontSize = 9;
                wsEmp.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                string[] empHeaders = {
                    "No", "Periode", "Departemen", "Nama Karyawan", "NIK", "Jabatan", "Kategori SAP", "Bulan Aktif", "Hari Onsite Total",
                    "Total Target Periode", "Total Realisasi Periode",
                    "Rata-rata Capaian (%)", "Close Rate AP (%)",
                    "Hazard Act", "Hazard Tgt",
                    "Inspeksi Act", "Inspeksi Tgt",
                    "Safety Talk Act", "Safety Talk Tgt",
                    "Observasi Act", "Observasi Tgt",
                    "Coaching Act", "Coaching Tgt",
                    "P5M Act *", "P5M Tgt",
                    "Status Kepatuhan Karyawan"
                };

                int eRow = 6;
                for (int i = 0; i < empHeaders.Length; i++)
                {
                    var cell = wsEmp.Cell(eRow, i + 1);
                    cell.Value = empHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    cell.Style.Font.FontColor = XLColor.White;

                    if (i == 9 || i == 10) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a"); // Target & Act
                    else if (i == 11) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8"); // Capaian
                    else if (i == 12) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46"); // Close Rate
                    else if (i >= 13 && i <= 22) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#334155"); // Programs
                    else if (i >= 23 && i <= 24) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#78350f"); // P5M
                    else if (i == 25) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a"); // Status
                    else cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a"); // Info
                }
                wsEmp.Row(eRow).Height = 28;

                int empIdx = 1;
                eRow = 7;
                string lastDept = "";

                foreach (var emp in employeeCumulative)
                {
                    int col = 1;
                    wsEmp.Cell(eRow, col++).Value = empIdx;
                    wsEmp.Cell(eRow, col++).Value = periodTitle;
                    wsEmp.Cell(eRow, col++).Value = emp.DepartmentName;
                    wsEmp.Cell(eRow, col++).Value = emp.Name;
                    wsEmp.Cell(eRow, col++).Value = emp.Nik;
                    wsEmp.Cell(eRow, col++).Value = emp.JabatanName;
                    wsEmp.Cell(eRow, col++).Value = emp.IsTargetSap ? "Target SAP" : (emp.IsActivelyReporting ? "Non-Target (Aktif)" : "Non-Target");
                    wsEmp.Cell(eRow, col++).Value = $"{emp.ActiveMonthsCount} Bulan";
                    wsEmp.Cell(eRow, col++).Value = $"{emp.TotalOnsiteDays} Hari";

                    var tgtCell = wsEmp.Cell(eRow, col++);
                    tgtCell.Value = emp.TotalTargetPeriod;
                    tgtCell.Style.NumberFormat.Format = "#,##0";
                    tgtCell.Style.Font.Bold = true;

                    var actCell = wsEmp.Cell(eRow, col++);
                    actCell.Value = emp.TotalActualPeriod;
                    actCell.Style.NumberFormat.Format = "#,##0";
                    actCell.Style.Font.Bold = true;

                    var capCell = wsEmp.Cell(eRow, col++);
                    capCell.Value = emp.AvgCapaian / 100.0;
                    capCell.Style.NumberFormat.Format = "0.0%";
                    capCell.Style.Font.Bold = true;
                    if (emp.AvgCapaian >= 80) capCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (emp.AvgCapaian >= 40) capCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");
                    else capCell.Style.Font.FontColor = XLColor.FromHtml("#000000");

                    var crCell = wsEmp.Cell(eRow, col++);
                    crCell.Value = emp.AvgCloseRate / 100.0;
                    crCell.Style.NumberFormat.Format = "0.0%";
                    if (emp.AvgCloseRate >= 80) crCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else crCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    wsEmp.Cell(eRow, col++).Value = emp.HazardActual;
                    wsEmp.Cell(eRow, col++).Value = emp.HazardTarget;
                    wsEmp.Cell(eRow, col++).Value = emp.InspeksiActual;
                    wsEmp.Cell(eRow, col++).Value = emp.InspeksiTarget;
                    wsEmp.Cell(eRow, col++).Value = emp.SafetyTalkActual;
                    wsEmp.Cell(eRow, col++).Value = emp.SafetyTalkTarget;
                    wsEmp.Cell(eRow, col++).Value = emp.ObservasiActual;
                    wsEmp.Cell(eRow, col++).Value = emp.ObservasiTarget;
                    wsEmp.Cell(eRow, col++).Value = emp.CoachingActual;
                    wsEmp.Cell(eRow, col++).Value = emp.CoachingTarget;
                    wsEmp.Cell(eRow, col++).Value = emp.P5mActual;
                    wsEmp.Cell(eRow, col++).Value = emp.P5mTarget;

                    var statCell = wsEmp.Cell(eRow, col++);
                    statCell.Value = emp.StatusKepatuhan;
                    statCell.Style.Font.Bold = true;

                    wsEmp.Cell(eRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsEmp.Cell(eRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsEmp.Cell(eRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsEmp.Cell(eRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsEmp.Cell(eRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsEmp.Cell(eRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsEmp.Cell(eRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsEmp.Cell(eRow, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsEmp.Cell(eRow, 9).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsEmp.Cell(eRow, 10).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsEmp.Cell(eRow, 11).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsEmp.Cell(eRow, 12).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    for (int c = 13; c <= 24; c++)
                    {
                        wsEmp.Cell(eRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsEmp.Cell(eRow, c).Style.NumberFormat.Format = "#,##0";
                    }
                    wsEmp.Cell(eRow, 25).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;

                    var eRange = wsEmp.Range(eRow, 1, eRow, empHeaders.Length);
                    eRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    eRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    eRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    eRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");

                    if (!string.IsNullOrEmpty(lastDept) && lastDept != emp.DepartmentName)
                    {
                        eRange.Style.Border.TopBorder = XLBorderStyleValues.Medium;
                        eRange.Style.Border.TopBorderColor = XLColor.FromHtml("#94a3b8");
                    }
                    lastDept = emp.DepartmentName;

                    if (emp.TotalTargetPeriod > 0 && emp.AvgCapaian == 0)
                    {
                        eRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");
                        wsEmp.Cell(eRow, 3).Style.Font.FontColor = XLColor.FromHtml("#b91c1c");
                    }
                    else if (emp.AvgCapaian >= 100.0)
                    {
                        eRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f0fdf4");
                    }
                    else if (eRow % 2 == 0)
                    {
                        eRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");
                    }

                    eRow++;
                    empIdx++;
                }

                wsEmp.SheetView.FreezeRows(6);
                wsEmp.Columns().AdjustToContents();
                foreach (var c in wsEmp.ColumnsUsed()) if (c.Width < 12) c.Width = 12;

                // ==============================================================
                // MONTHLY INDIVIDUAL SHEETS (PISAHKAN PER BULAN)
                // ==============================================================
                if (splitMonthlySheets)
                {
                    foreach (var (mYear, mMonth, mLabel) in periodMonths)
                    {
                        string safeSheetName = mLabel.Length > 30 ? mLabel.Substring(0, 30) : mLabel;
                        safeSheetName = safeSheetName.Replace("/", "-").Replace("\\", "-").Replace("?", "").Replace("*", "").Replace("[", "(").Replace("]", ")");
                        
                        var wsMonth = workbook.Worksheets.Add(safeSheetName);
                        wsMonth.ShowGridLines = true;

                        var curMonthEmps = monthlyEmployeeLogs
                            .Where(x => x.Year == mYear && x.Month == mMonth)
                            .Select(x => x.Emp)
                            .ToList();

                        var curMonthDepts = monthlyDeptSummaries
                            .Where(x => x.Year == mYear && x.Month == mMonth)
                            .OrderByDescending(d => d.CapaianRate)
                            .ThenByDescending(d => d.Actual)
                            .ToList();

                        int mTotalTarget = curMonthDepts.Sum(d => d.Target);
                        int mTotalActual = curMonthDepts.Sum(d => d.Actual);
                        double mAvgCapaian = mTotalTarget > 0 ? Math.Min(100.0, Math.Round((double)mTotalActual / mTotalTarget * 100.0, 1)) : 0.0;
                        double mAvgCloseRate = curMonthDepts.Any() ? Math.Round(curMonthDepts.Average(d => d.CloseRate), 1) : 100.0;

                        // Title
                        wsMonth.Cell(1, 1).Value = $"LAPORAN PENCAPAIAN KINERJA SAP - {mLabel.ToUpper()}";
                        wsMonth.Cell(1, 1).Style.Font.Bold = true;
                        wsMonth.Cell(1, 1).Style.Font.FontSize = 14;
                        wsMonth.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                        wsMonth.Cell(2, 1).Value = $"Perusahaan: {selectedCompany.NamaPerusahaan}{deptFilterTxt} | Filter Target: {targetFilterLbl}";
                        wsMonth.Cell(2, 1).Style.Font.Bold = true;
                        wsMonth.Cell(2, 1).Style.Font.FontSize = 10;
                        wsMonth.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                        wsMonth.Cell(3, 1).Value = $"Total Departemen: {curMonthDepts.Count} Klub | Skuad Aktif: {curMonthEmps.Count} Karyawan | Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                        wsMonth.Cell(3, 1).Style.Font.Italic = true;
                        wsMonth.Cell(3, 1).Style.Font.FontSize = 9;
                        wsMonth.Cell(3, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                        // Monthly Mini KPI Card Banner (Row 5 & 6)
                        var mKpis = new[] {
                            (Title: "SKUAD AKTIF", Value: curMonthEmps.Count.ToString("#,##0"), Color: "#1e3a8a", StartCol: 1, EndCol: 3),
                            (Title: "TARGET MTD", Value: mTotalTarget.ToString("#,##0"), Color: "#0f172a", StartCol: 4, EndCol: 6),
                            (Title: "REALISASI MTD", Value: mTotalActual.ToString("#,##0"), Color: "#0369a1", StartCol: 7, EndCol: 9),
                            (Title: "CAPAIAN MTD (%)", Value: $"{mAvgCapaian:0.0}%", Color: mAvgCapaian >= 80 ? "#15803d" : "#b91c1c", StartCol: 10, EndCol: 12),
                            (Title: "CLOSE RATE AP (%)", Value: $"{mAvgCloseRate:0.0}%", Color: "#047857", StartCol: 13, EndCol: 15)
                        };

                        foreach (var kpi in mKpis)
                        {
                            var rTop = wsMonth.Range(5, kpi.StartCol, 5, kpi.EndCol);
                            rTop.Merge();
                            rTop.Value = kpi.Title;
                            rTop.Style.Font.Bold = true;
                            rTop.Style.Font.FontSize = 8.5;
                            rTop.Style.Font.FontColor = XLColor.White;
                            rTop.Style.Fill.BackgroundColor = XLColor.FromHtml(kpi.Color);
                            rTop.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                            var rVal = wsMonth.Range(6, kpi.StartCol, 6, kpi.EndCol);
                            rVal.Merge();
                            rVal.Value = kpi.Value;
                            rVal.Style.Font.Bold = true;
                            rVal.Style.Font.FontSize = 13;
                            rVal.Style.Font.FontColor = XLColor.FromHtml(kpi.Color);
                            rVal.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");
                            rVal.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                            var cardRange = wsMonth.Range(5, kpi.StartCol, 6, kpi.EndCol);
                            cardRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                            cardRange.Style.Border.OutsideBorderColor = XLColor.FromHtml(kpi.Color);
                        }
                        wsMonth.Row(5).Height = 18;
                        wsMonth.Row(6).Height = 22;

                        // Section 1: Rekap Departemen Bulan Ini
                        int mRow = 8;
                        wsMonth.Cell(mRow, 1).Value = $"A. REKAPITULASI KLUB (DEPARTEMEN) - {mLabel.ToUpper()}";
                        wsMonth.Cell(mRow, 1).Style.Font.Bold = true;
                        wsMonth.Cell(mRow, 1).Style.Font.FontSize = 11;
                        wsMonth.Cell(mRow, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");
                        mRow++;

                        string[] mDeptHeaders = {
                            "Pos", "Klub (Departemen)", "Skuad", "Target MTD", "Realisasi MTD",
                            "Capaian MTD (%)", "Close Rate AP (%)",
                            "Hazard Act", "Hazard Tgt",
                            "Inspeksi Act", "Inspeksi Tgt",
                            "Safety Talk Act", "Safety Talk Tgt",
                            "Observasi Act", "Observasi Tgt",
                            "Coaching Act", "Coaching Tgt",
                            "P5M Act *", "P5M Tgt",
                            "Status Evaluasi"
                        };

                        for (int i = 0; i < mDeptHeaders.Length; i++)
                        {
                            var cell = wsMonth.Cell(mRow, i + 1);
                            cell.Value = mDeptHeaders[i];
                            cell.Style.Font.Bold = true;
                            cell.Style.Font.FontSize = 9.5;
                            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                            cell.Style.Font.FontColor = XLColor.White;

                            if (i == 5) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8");
                            else if (i == 6) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46");
                            else if (i >= 7 && i <= 18) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#334155");
                            else if (i == 19) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                            else cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                        }
                        wsMonth.Row(mRow).Height = 26;

                        int mDeptPos = 1;
                        mRow++;
                        foreach (var d in curMonthDepts)
                        {
                            int col = 1;
                            wsMonth.Cell(mRow, col++).Value = mDeptPos;
                            wsMonth.Cell(mRow, col++).Value = d.DeptName;
                            wsMonth.Cell(mRow, col++).Value = d.Skuad;

                            var cTgt = wsMonth.Cell(mRow, col++);
                            cTgt.Value = d.Target;
                            cTgt.Style.NumberFormat.Format = "#,##0";
                            cTgt.Style.Font.Bold = true;

                            var cAct = wsMonth.Cell(mRow, col++);
                            cAct.Value = d.Actual;
                            cAct.Style.NumberFormat.Format = "#,##0";
                            cAct.Style.Font.Bold = true;

                            var cCap = wsMonth.Cell(mRow, col++);
                            cCap.Value = d.CapaianRate / 100.0;
                            cCap.Style.NumberFormat.Format = "0.0%";
                            cCap.Style.Font.Bold = true;
                            if (d.CapaianRate >= 80) cCap.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                            else if (d.CapaianRate >= 40) cCap.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                            var cCr = wsMonth.Cell(mRow, col++);
                            cCr.Value = d.CloseRate / 100.0;
                            cCr.Style.NumberFormat.Format = "0.0%";
                            if (d.CloseRate >= 80) cCr.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                            else cCr.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                            wsMonth.Cell(mRow, col++).Value = d.HazardAct;
                            wsMonth.Cell(mRow, col++).Value = d.HazardTgt;
                            wsMonth.Cell(mRow, col++).Value = d.InspAct;
                            wsMonth.Cell(mRow, col++).Value = d.InspTgt;
                            wsMonth.Cell(mRow, col++).Value = d.StAct;
                            wsMonth.Cell(mRow, col++).Value = d.StTgt;
                            wsMonth.Cell(mRow, col++).Value = d.ObsAct;
                            wsMonth.Cell(mRow, col++).Value = d.ObsTgt;
                            wsMonth.Cell(mRow, col++).Value = d.CoachAct;
                            wsMonth.Cell(mRow, col++).Value = d.CoachTgt;
                            wsMonth.Cell(mRow, col++).Value = d.P5mAct;
                            wsMonth.Cell(mRow, col++).Value = d.P5mTgt;

                            string statusDept;
                            if (d.CapaianRate >= 100.0) statusDept = "🏆 Podium / Sempurna (100%)";
                            else if (d.CapaianRate >= 80.0) statusDept = "🟢 Patuh (80-99%)";
                            else if (d.CapaianRate >= 40.0) statusDept = "🟡 Evaluasi (40-79%)";
                            else statusDept = "🔴 Kritis (<40%)";

                            var cStat = wsMonth.Cell(mRow, col++);
                            cStat.Value = statusDept;
                            cStat.Style.Font.Bold = true;

                            wsMonth.Cell(mRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            wsMonth.Cell(mRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                            wsMonth.Cell(mRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            wsMonth.Cell(mRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            wsMonth.Cell(mRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            wsMonth.Cell(mRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            wsMonth.Cell(mRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            for (int c = 8; c <= 19; c++)
                            {
                                wsMonth.Cell(mRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                                wsMonth.Cell(mRow, c).Style.NumberFormat.Format = "#,##0";
                            }

                            var rowRange = wsMonth.Range(mRow, 1, mRow, mDeptHeaders.Length);
                            rowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                            rowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                            rowRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                            rowRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                            if (mRow % 2 == 0) rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                            mRow++;
                            mDeptPos++;
                        }

                        // Section 2: Detail Seluruh Karyawan Bulan Ini
                        mRow += 2;
                        wsMonth.Cell(mRow, 1).Value = $"B. DETAIL PENCAPAIAN SELURUH KARYAWAN - {mLabel.ToUpper()}";
                        wsMonth.Cell(mRow, 1).Style.Font.Bold = true;
                        wsMonth.Cell(mRow, 1).Style.Font.FontSize = 11;
                        wsMonth.Cell(mRow, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");
                        mRow++;

                        string[] mEmpHeaders = {
                            "No", "Bulan", "Departemen", "Nama Karyawan", "NIK", "Jabatan", "Kategori SAP", "Hari Onsite",
                            "Target MTD", "Realisasi MTD", "Capaian (%)", "Close Rate (%)",
                            "Hazard Act", "Hazard Tgt",
                            "Inspeksi Act", "Inspeksi Tgt",
                            "Safety Talk Act", "Safety Talk Tgt",
                            "Observasi Act", "Observasi Tgt",
                            "Coaching Act", "Coaching Tgt",
                            "P5M Act *", "P5M Tgt",
                            "Status Kepatuhan Karyawan"
                        };

                        int empHeaderRow = mRow;
                        for (int i = 0; i < mEmpHeaders.Length; i++)
                        {
                            var cell = wsMonth.Cell(mRow, i + 1);
                            cell.Value = mEmpHeaders[i];
                            cell.Style.Font.Bold = true;
                            cell.Style.Font.FontSize = 9.5;
                            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                            cell.Style.Font.FontColor = XLColor.White;

                            if (i == 8 || i == 9) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                            else if (i == 10) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8");
                            else if (i == 11) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46");
                            else if (i >= 12 && i <= 21) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#334155");
                            else if (i >= 22 && i <= 23) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#78350f");
                            else if (i == 24) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                            else cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                        }
                        wsMonth.Row(mRow).Height = 26;

                        int mEmpIdx = 1;
                        mRow++;
                        var sortedEmps = curMonthEmps
                            .OrderBy(e => (string)e.departmentName)
                            .ThenByDescending(e => (double)e.complianceRate >= 100.0 ? 1 : 0)
                            .ThenByDescending(e => (double)e.complianceRate)
                            .ThenByDescending(e => (int)e.mtdTotalActual)
                            .ToList();

                        string mCurDept = "";
                        foreach (var emp in sortedEmps)
                        {
                            int col = 1;
                            wsMonth.Cell(mRow, col++).Value = mEmpIdx;
                            wsMonth.Cell(mRow, col++).Value = mLabel;
                            wsMonth.Cell(mRow, col++).Value = (string)emp.departmentName;
                            wsMonth.Cell(mRow, col++).Value = (string)emp.karyawanName;
                            wsMonth.Cell(mRow, col++).Value = (string)emp.nik;
                            wsMonth.Cell(mRow, col++).Value = (string)emp.jabatanName;
                            wsMonth.Cell(mRow, col++).Value = (bool)emp.isTargetSap ? "Target SAP" : ((bool)emp.isActivelyReporting ? "Non-Target (Aktif)" : "Non-Target");
                            wsMonth.Cell(mRow, col++).Value = (int)emp.onsiteDays;

                            var mTgt = wsMonth.Cell(mRow, col++);
                            mTgt.Value = (int)emp.mtdTotalTarget;
                            mTgt.Style.NumberFormat.Format = "#,##0";
                            mTgt.Style.Font.Bold = true;

                            var mAct = wsMonth.Cell(mRow, col++);
                            mAct.Value = (int)emp.mtdTotalActual;
                            mAct.Style.NumberFormat.Format = "#,##0";
                            mAct.Style.Font.Bold = true;

                            double capRate = (double)emp.complianceRate;
                            var mCap = wsMonth.Cell(mRow, col++);
                            mCap.Value = capRate / 100.0;
                            mCap.Style.NumberFormat.Format = "0.0%";
                            mCap.Style.Font.Bold = true;
                            if (capRate >= 80) mCap.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                            else if (capRate >= 40) mCap.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                            double crRate = (double)emp.closeRate;
                            var mCr = wsMonth.Cell(mRow, col++);
                            mCr.Value = crRate / 100.0;
                            mCr.Style.NumberFormat.Format = "0.0%";
                            if (crRate >= 80) mCr.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                            else mCr.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                            wsMonth.Cell(mRow, col++).Value = (int)emp.hazard.actual;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.hazard.target;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.inspeksi.actual;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.inspeksi.target;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.safetyTalk.actual;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.safetyTalk.target;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.observasi.actual;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.observasi.target;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.coaching.actual;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.coaching.target;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.p5m.actual;
                            wsMonth.Cell(mRow, col++).Value = (int)emp.p5m.target;

                            string statusKaryawan;
                            if (capRate >= 100.0) statusKaryawan = "⭐ Tuntas 100%";
                            else if (capRate >= 80.0) statusKaryawan = "✅ Patuh (80-99%)";
                            else if (capRate >= 40.0) statusKaryawan = "⚠️ Sebagian (40-79%)";
                            else statusKaryawan = "❌ Kritis (<40%)";

                            var mStat = wsMonth.Cell(mRow, col++);
                            mStat.Value = statusKaryawan;
                            mStat.Style.Font.Bold = true;

                            wsMonth.Cell(mRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            wsMonth.Cell(mRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                            wsMonth.Cell(mRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                            wsMonth.Cell(mRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            wsMonth.Cell(mRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                            wsMonth.Cell(mRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            wsMonth.Cell(mRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                            wsMonth.Cell(mRow, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            wsMonth.Cell(mRow, 9).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            wsMonth.Cell(mRow, 10).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            wsMonth.Cell(mRow, 11).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                            for (int c = 12; c <= 23; c++)
                            {
                                wsMonth.Cell(mRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                                wsMonth.Cell(mRow, c).Style.NumberFormat.Format = "#,##0";
                            }
                            wsMonth.Cell(mRow, 24).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;

                            var eRowRange = wsMonth.Range(mRow, 1, mRow, mEmpHeaders.Length);
                            eRowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                            eRowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                            eRowRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                            eRowRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");

                            if (!string.IsNullOrEmpty(mCurDept) && mCurDept != (string)emp.departmentName)
                            {
                                eRowRange.Style.Border.TopBorder = XLBorderStyleValues.Medium;
                                eRowRange.Style.Border.TopBorderColor = XLColor.FromHtml("#94a3b8");
                            }
                            mCurDept = (string)emp.departmentName;

                            if ((int)emp.mtdTotalTarget > 0 && capRate == 0)
                            {
                                eRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");
                            }
                            else if (capRate >= 100.0)
                            {
                                eRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f0fdf4");
                            }
                            else if (mRow % 2 == 0)
                            {
                                eRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");
                            }

                            mRow++;
                            mEmpIdx++;
                        }

                        wsMonth.SheetView.FreezeRows(empHeaderRow);
                        wsMonth.Columns().AdjustToContents();
                        foreach (var c in wsMonth.ColumnsUsed()) if (c.Width < 12) c.Width = 12;
                    }
                }

                // ==============================================================
                // SHEET LAST: MATRIKS BULANAN KARYAWAN (AUDIT & PIVOT FRIENDLY)
                // ==============================================================
                var wsMonthly = workbook.Worksheets.Add("Matriks Bulanan Karyawan");
                wsMonthly.ShowGridLines = true;

                // Title Block
                wsMonthly.Cell(1, 1).Value = "LOG PENCAPAIAN KARYAWAN BULANAN (AUDIT PERIODE)";
                wsMonthly.Cell(1, 1).Style.Font.Bold = true;
                wsMonthly.Cell(1, 1).Style.Font.FontSize = 14;
                wsMonthly.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                wsMonthly.Cell(2, 1).Value = $"PERIODE: {periodTitle} | Perusahaan: {selectedCompany.NamaPerusahaan}";
                wsMonthly.Cell(2, 1).Style.Font.Bold = true;
                wsMonthly.Cell(2, 1).Style.Font.FontSize = 11;
                wsMonthly.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                wsMonthly.Cell(3, 1).Value = "Sheet ini menyajikan log bulanan perorangan karyawan. Ideal untuk analisis Pivot Table, VLOOKUP, dan Audit K3.";
                wsMonthly.Cell(3, 1).Style.Font.Italic = true;
                wsMonthly.Cell(3, 1).Style.Font.FontSize = 9;
                wsMonthly.Cell(3, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                string[] mHeaders = {
                    "No", "Tahun", "Bulan", "Periode", "Departemen", "Nama Karyawan", "NIK", "Jabatan", "Kategori SAP", "Hari Onsite",
                    "Target MTD", "Realisasi MTD", "Capaian (%)", "Close Rate (%)",
                    "Hazard Act", "Hazard Tgt",
                    "Inspeksi Act", "Inspeksi Tgt",
                    "Safety Talk Act", "Safety Talk Tgt",
                    "Observasi Act", "Observasi Tgt",
                    "Coaching Act", "Coaching Tgt",
                    "P5M Act *", "P5M Tgt"
                };

                int mFlatRow = 5;
                for (int i = 0; i < mHeaders.Length; i++)
                {
                    var cell = wsMonthly.Cell(mFlatRow, i + 1);
                    cell.Value = mHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    cell.Style.Font.FontColor = XLColor.White;

                    if (i == 10 || i == 11) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                    else if (i == 12) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1d4ed8");
                    else if (i == 13) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065f46");
                    else if (i >= 14 && i <= 23) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#334155");
                    else if (i >= 24) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#78350f");
                    else cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                }
                wsMonthly.Row(mFlatRow).Height = 26;

                int mIdx = 1;
                mFlatRow = 6;
                foreach (var log in monthlyEmployeeLogs.OrderBy(x => x.Year).ThenBy(x => x.Month).ThenBy(x => (string)x.Emp.departmentName).ThenBy(x => (string)x.Emp.karyawanName))
                {
                    var emp = log.Emp;
                    int col = 1;
                    wsMonthly.Cell(mFlatRow, col++).Value = mIdx;
                    wsMonthly.Cell(mFlatRow, col++).Value = log.Year;
                    wsMonthly.Cell(mFlatRow, col++).Value = log.Month;
                    wsMonthly.Cell(mFlatRow, col++).Value = log.MonthLabel;
                    wsMonthly.Cell(mFlatRow, col++).Value = (string)emp.departmentName;
                    wsMonthly.Cell(mFlatRow, col++).Value = (string)emp.karyawanName;
                    wsMonthly.Cell(mFlatRow, col++).Value = (string)emp.nik;
                    wsMonthly.Cell(mFlatRow, col++).Value = (string)emp.jabatanName;
                    wsMonthly.Cell(mFlatRow, col++).Value = (bool)emp.isTargetSap ? "Target SAP" : "Non-Target";
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.onsiteDays;

                    var mTgt = wsMonthly.Cell(mFlatRow, col++);
                    mTgt.Value = (int)emp.mtdTotalTarget;
                    mTgt.Style.NumberFormat.Format = "#,##0";
                    mTgt.Style.Font.Bold = true;

                    var mAct = wsMonthly.Cell(mFlatRow, col++);
                    mAct.Value = (int)emp.mtdTotalActual;
                    mAct.Style.NumberFormat.Format = "#,##0";
                    mAct.Style.Font.Bold = true;

                    double capRate = (double)emp.complianceRate;
                    var mCap = wsMonthly.Cell(mFlatRow, col++);
                    mCap.Value = capRate / 100.0;
                    mCap.Style.NumberFormat.Format = "0.0%";
                    if (capRate >= 80) mCap.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (capRate >= 40) mCap.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    double crRate = (double)emp.closeRate;
                    var mCr = wsMonthly.Cell(mFlatRow, col++);
                    mCr.Value = crRate / 100.0;
                    mCr.Style.NumberFormat.Format = "0.0%";
                    if (crRate >= 80) mCr.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else mCr.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.hazard.actual;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.hazard.target;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.inspeksi.actual;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.inspeksi.target;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.safetyTalk.actual;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.safetyTalk.target;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.observasi.actual;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.observasi.target;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.coaching.actual;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.coaching.target;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.p5m.actual;
                    wsMonthly.Cell(mFlatRow, col++).Value = (int)emp.p5m.target;

                    wsMonthly.Cell(mFlatRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsMonthly.Cell(mFlatRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsMonthly.Cell(mFlatRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsMonthly.Cell(mFlatRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsMonthly.Cell(mFlatRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsMonthly.Cell(mFlatRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsMonthly.Cell(mFlatRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsMonthly.Cell(mFlatRow, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsMonthly.Cell(mFlatRow, 9).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsMonthly.Cell(mFlatRow, 10).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsMonthly.Cell(mFlatRow, 11).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsMonthly.Cell(mFlatRow, 12).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsMonthly.Cell(mFlatRow, 13).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsMonthly.Cell(mFlatRow, 14).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    for (int c = 15; c <= 26; c++)
                    {
                        wsMonthly.Cell(mFlatRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsMonthly.Cell(mFlatRow, c).Style.NumberFormat.Format = "#,##0";
                    }

                    var mRange = wsMonthly.Range(mFlatRow, 1, mFlatRow, mHeaders.Length);
                    mRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    mRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    mRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    mRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (mFlatRow % 2 == 0) mRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    mFlatRow++;
                    mIdx++;
                }

                wsMonthly.SheetView.FreezeRows(5);
                wsMonthly.Columns().AdjustToContents();
                foreach (var c in wsMonthly.ColumnsUsed()) if (c.Width < 12) c.Width = 12;

                using (var stream = new MemoryStream())
                {
                    workbook.SaveAs(stream);
                    var content = stream.ToArray();
                    string safeCompName = string.Concat((selectedCompany.NamaPerusahaan ?? "Company").Split(Path.GetInvalidFileNameChars())).Replace(" ", "_");
                    string safeDeptName = string.IsNullOrEmpty(departmentName) ? "Semua_Dept" : string.Concat(departmentName.Split(Path.GetInvalidFileNameChars())).Replace(" ", "_");
                    string fileName = $"Laporan_SAP_Rentang_Periode_{safeCompName}_{safeDeptName}_{sMonth}_{sYear}_sd_{eMonth}_{eYear}.xlsx";
                    return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
                }
            }
        }

        [HttpGet]
        public async Task<IActionResult> ExportTargetAnomaliesExcel(int? companyId = null, int? year = null, int? month = null, int? parentId = null)
        {
            var userNik = User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
                          ?? User.FindFirst("Nrp")?.Value 
                          ?? User.Identity?.Name;
            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isAdmin = User.IsInRole("Admin") 
                          || User.IsInRole("Administrator") 
                          || string.Equals(roleClaim, "Admin", StringComparison.OrdinalIgnoreCase) 
                          || string.Equals(roleClaim, "Administrator", StringComparison.OrdinalIgnoreCase) 
                          || string.Equals(userNik, "24051940986", StringComparison.OrdinalIgnoreCase);
            if (!isAdmin)
            {
                return Forbid();
            }

            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;

            string[] monthNames = { "", "Januari", "Februari", "Maret", "April", "Mei", "Juni", "Juli", "Agustus", "September", "Oktober", "November", "Desember" };
            string monthName = (selectedMonth >= 1 && selectedMonth <= 12) ? monthNames[selectedMonth] : selectedMonth.ToString();
            string periodFormatted = $"{monthName.ToUpper()} {selectedYear}";

            var (resolvedCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var targetCompanyId = companyId ?? resolvedCompanyId;
            if (targetCompanyId == 0) targetCompanyId = 1;

            var selectedCompany = await _context.Perusahaans.FirstOrDefaultAsync(p => p.PerusahaanId == targetCompanyId);
            if (selectedCompany == null)
            {
                return NotFound("Perusahaan tidak ditemukan.");
            }

            int? effectiveParentScope = (selectedCompany.PerusahaanId == 1 && parentId.HasValue) ? parentId.Value : null;

            // Selalu ambil seluruh karyawan termasuk non-target untuk audit akurat
            var employees = await GetEmployeesComplianceData(selectedCompany.PerusahaanId, null, selectedYear, selectedMonth, effectiveParentScope, includeNonTarget: true);

            var underTargetedSupervisors = employees
                .Where(e => (bool)(e.isPotentialSupervisorNonSap ?? false))
                .OrderBy(e => (string)e.departmentName)
                .ThenBy(e => (string)e.karyawanName)
                .ToList();

            var overTargetedNonStaff = employees
                .Where(e => (bool)(e.isNonStaffTargetedSap ?? false))
                .OrderBy(e => (string)e.departmentName)
                .ThenBy(e => (string)e.karyawanName)
                .ToList();

            using (var workbook = new XLWorkbook())
            {
                // ==========================================
                // SHEET 1: JABATAN WAJIB SAP (PENGAWAS) TAPI TARGET 0 DI ONE DB
                // ==========================================
                var wsUnder = workbook.Worksheets.Add("1. Pengawas Target 0");
                wsUnder.ShowGridLines = true;

                // Title Banner
                wsUnder.Cell(1, 1).Value = "AUDIT MASTER DATA: JABATAN MASUK LIST WAJIB SAP (PENGAWAS) TETAPI TARGET 0 DI ONE DB";
                wsUnder.Cell(1, 1).Style.Font.Bold = true;
                wsUnder.Cell(1, 1).Style.Font.FontSize = 13;
                wsUnder.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#991b1b");

                wsUnder.Cell(2, 1).Value = $"PERUSAHAAN: {selectedCompany.NamaPerusahaan} | PERIODE: {periodFormatted}";
                wsUnder.Cell(2, 1).Style.Font.Bold = true;
                wsUnder.Cell(2, 1).Style.Font.FontSize = 11;
                wsUnder.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                wsUnder.Cell(3, 1).Value = $"Total Ditemukan: {underTargetedSupervisors.Count} Orang | Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                wsUnder.Cell(3, 1).Style.Font.Italic = true;
                wsUnder.Cell(3, 1).Style.Font.FontSize = 9.5;
                wsUnder.Cell(3, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                wsUnder.Cell(4, 1).Value = "Keterangan: Karyawan di bawah ini jabatannya masuk list pengawas operasional (Foreman, Supervisor, Supt, Manager, Officer, dll). Namun di ONE DB status level jabatannya di-set 'NON SAP', sehingga target bulanan menjadi 0.";
                wsUnder.Cell(4, 1).Style.Font.FontSize = 9.5;
                wsUnder.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#b91c1c");

                string[] underHeaders = new[] {
                    "No", "NIK", "Nama Lengkap", "Departemen", "Jabatan ONE DB (Master)", "Jabatan Standar",
                    "Kategori Jabatan SAP", "Status di ONE DB", "Total Aktual SAP", "Aktual Hazard (HZ)",
                    "Aktual Inspeksi (IP)", "Aktual Safety Talk (ST)", "Keterangan Anomali", "Rekomendasi Tindak Lanjut HR / HSE"
                };

                for (int i = 0; i < underHeaders.Length; i++)
                {
                    var cell = wsUnder.Cell(6, i + 1);
                    cell.Value = underHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#991b1b");
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                }
                wsUnder.Row(6).Height = 26;

                int row = 7;
                int no = 1;
                foreach (var emp in underTargetedSupervisors)
                {
                    int totalAct = (int)(emp.mtdTotalActual ?? emp.totalActualAll ?? 0);
                    int hzAct = (int)(emp.hazard?.actual ?? 0);
                    int ipAct = (int)(emp.inspeksi?.actual ?? 0);
                    int stAct = (int)(emp.safetyTalk?.actual ?? 0);

                    wsUnder.Cell(row, 1).Value = no++;
                    wsUnder.Cell(row, 2).Value = (string)emp.nik;
                    wsUnder.Cell(row, 3).Value = (string)emp.karyawanName;
                    wsUnder.Cell(row, 4).Value = (string)emp.departmentName;
                    wsUnder.Cell(row, 5).Value = (string)(emp.namaJabatanExisting ?? emp.jabatanName ?? "-");
                    wsUnder.Cell(row, 6).Value = (string)(emp.namaJabatanStandar ?? "-");
                    wsUnder.Cell(row, 7).Value = "Masuk List Wajib SAP (Pengawas Operasional)";
                    wsUnder.Cell(row, 8).Value = "NON SAP (Target 0)";
                    wsUnder.Cell(row, 9).Value = totalAct;
                    wsUnder.Cell(row, 10).Value = hzAct;
                    wsUnder.Cell(row, 11).Value = ipAct;
                    wsUnder.Cell(row, 12).Value = stAct;
                    wsUnder.Cell(row, 13).Value = (string)(emp.alasanTargetZero ?? "Override daftar NIK/jabatan di ONE DB");
                    wsUnder.Cell(row, 14).Value = "Ubah level jabatan di ONE DB menjadi Pengawas agar terdaftar di skuad target K3 bulanan";

                    wsUnder.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsUnder.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsUnder.Cell(row, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsUnder.Cell(row, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsUnder.Cell(row, 8).Style.Font.Bold = true;
                    wsUnder.Cell(row, 8).Style.Font.FontColor = XLColor.FromHtml("#b91c1c");

                    for (int c = 9; c <= 12; c++)
                    {
                        wsUnder.Cell(row, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsUnder.Cell(row, c).Style.Font.Bold = (c == 9 && totalAct > 0);
                        if (c == 9 && totalAct > 0)
                        {
                            wsUnder.Cell(row, c).Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                        }
                    }

                    var rRange = wsUnder.Range(row, 1, row, underHeaders.Length);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (row % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fff1f2");

                    row++;
                }

                wsUnder.SheetView.FreezeRows(6);
                wsUnder.Columns().AdjustToContents();

                // ==========================================
                // SHEET 2: JABATAN TIDAK WAJIB SAP (PELAKSANA) TETAPI DIBERI TARGET SAP
                // ==========================================
                var wsOver = workbook.Worksheets.Add("2. Non-Staf Tertarget");
                wsOver.ShowGridLines = true;

                // Title Banner
                wsOver.Cell(1, 1).Value = "AUDIT MASTER DATA: JABATAN TIDAK WAJIB SAP (NON-STAF / PELAKSANA) TETAPI DIBERI TARGET SAP";
                wsOver.Cell(1, 1).Style.Font.Bold = true;
                wsOver.Cell(1, 1).Style.Font.FontSize = 13;
                wsOver.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#c2410c");

                wsOver.Cell(2, 1).Value = $"PERUSAHAAN: {selectedCompany.NamaPerusahaan} | PERIODE: {periodFormatted}";
                wsOver.Cell(2, 1).Style.Font.Bold = true;
                wsOver.Cell(2, 1).Style.Font.FontSize = 11;
                wsOver.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                wsOver.Cell(3, 1).Value = $"Total Ditemukan: {overTargetedNonStaff.Count} Orang | Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                wsOver.Cell(3, 1).Style.Font.Italic = true;
                wsOver.Cell(3, 1).Style.Font.FontSize = 9.5;
                wsOver.Cell(3, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                wsOver.Cell(4, 1).Value = "Keterangan: Karyawan di bawah ini berjabatan pelaksana teknis / non-staf (Cook, Operator, Helper, Crew, Mekanik, Driver, dll) yang tidak wajib target SAP, tetapi di master diberi beban target pengawas.";
                wsOver.Cell(4, 1).Style.Font.FontSize = 9.5;
                wsOver.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#c2410c");

                string[] overHeaders = new[] {
                    "No", "NIK", "Nama Lengkap", "Departemen", "Jabatan ONE DB (Master)", "Jabatan Standar",
                    "Kategori Jabatan SAP", "Status di Master", "Target Total", "Target Hazard (HZ)", "Target Inspeksi (IP)",
                    "Target Safety Talk (ST)", "Total Aktual SAP", "Aktual Hazard (HZ)", "Aktual Inspeksi (IP)",
                    "Aktual Safety Talk (ST)", "% Capaian", "Keterangan Anomali", "Rekomendasi Tindak Lanjut HR / HSE"
                };

                for (int i = 0; i < overHeaders.Length; i++)
                {
                    var cell = wsOver.Cell(6, i + 1);
                    cell.Value = overHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#c2410c");
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                }
                wsOver.Row(6).Height = 26;

                int oRow = 7;
                int oNo = 1;
                foreach (var emp in overTargetedNonStaff)
                {
                    int tgtTotal = (int)emp.mtdTotalTarget;
                    int tgtHz = (int)emp.hazard.target;
                    int tgtIp = (int)emp.inspeksi.target;
                    int tgtSt = (int)emp.safetyTalk.target;

                    int actTotal = (int)emp.mtdTotalActual;
                    int actHz = (int)emp.hazard.actual;
                    int actIp = (int)emp.inspeksi.actual;
                    int actSt = (int)emp.safetyTalk.actual;
                    double rate = (double)emp.complianceRate;

                    wsOver.Cell(oRow, 1).Value = oNo++;
                    wsOver.Cell(oRow, 2).Value = (string)emp.nik;
                    wsOver.Cell(oRow, 3).Value = (string)emp.karyawanName;
                    wsOver.Cell(oRow, 4).Value = (string)emp.departmentName;
                    wsOver.Cell(oRow, 5).Value = (string)(emp.namaJabatanExisting ?? emp.jabatanName ?? "-");
                    wsOver.Cell(oRow, 6).Value = (string)(emp.namaJabatanStandar ?? "-");
                    wsOver.Cell(oRow, 7).Value = "Tidak Wajib SAP (Pelaksana / Non-Staf)";
                    wsOver.Cell(oRow, 8).Value = "Tertarget SAP (Over-Target)";
                    wsOver.Cell(oRow, 9).Value = tgtTotal;
                    wsOver.Cell(oRow, 10).Value = tgtHz;
                    wsOver.Cell(oRow, 11).Value = tgtIp;
                    wsOver.Cell(oRow, 12).Value = tgtSt;
                    wsOver.Cell(oRow, 13).Value = actTotal;
                    wsOver.Cell(oRow, 14).Value = actHz;
                    wsOver.Cell(oRow, 15).Value = actIp;
                    wsOver.Cell(oRow, 16).Value = actSt;
                    wsOver.Cell(oRow, 17).Value = $"{rate:F1}%";
                    wsOver.Cell(oRow, 18).Value = "Jabatan pelaksana/non-staf yang harusnya tidak wajib SAP, namun di master diberi target";
                    wsOver.Cell(oRow, 19).Value = "Kaji ulang master: Ubah status menjadi Non-Target jika murni pelaksana operasional non-pengawas";

                    wsOver.Cell(oRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsOver.Cell(oRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsOver.Cell(oRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsOver.Cell(oRow, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsOver.Cell(oRow, 8).Style.Font.Bold = true;
                    wsOver.Cell(oRow, 8).Style.Font.FontColor = XLColor.FromHtml("#c2410c");

                    for (int c = 9; c <= 17; c++)
                    {
                        wsOver.Cell(oRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    wsOver.Cell(oRow, 9).Style.Font.Bold = true;
                    wsOver.Cell(oRow, 13).Style.Font.Bold = true;
                    if (actTotal > 0)
                    {
                        wsOver.Cell(oRow, 13).Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    }

                    var oRowRange = wsOver.Range(oRow, 1, oRow, overHeaders.Length);
                    oRowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    oRowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#fed7aa");
                    oRowRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    oRowRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#fed7aa");
                    if (oRow % 2 == 0) oRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fff7ed");

                    oRow++;
                }

                wsOver.SheetView.FreezeRows(6);
                wsOver.Columns().AdjustToContents();

                using (var stream = new MemoryStream())
                {
                    workbook.SaveAs(stream);
                    var content = stream.ToArray();
                    string safeCompName = string.Concat((selectedCompany.NamaPerusahaan ?? "Company").Split(Path.GetInvalidFileNameChars())).Replace(" ", "_");
                    string fileName = $"Audit_Anomali_Target_SAP_{safeCompName}_{monthName}_{selectedYear}.xlsx";
                    return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
                }
            }
        }

        [HttpGet]
        public async Task<IActionResult> ExportSapDetailToExcel(int? companyId = null, string mode = "dept", string? departmentName = null, int? year = null, int? month = null, string targetFilter = "target", int? parentId = null)
        {
            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;

            var startOfMonth = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonth = startOfMonth.AddMonths(1).AddDays(-1);

            string[] monthNames = { "", "Januari", "Februari", "Maret", "April", "Mei", "Juni", "Juli", "Agustus", "September", "Oktober", "November", "Desember" };
            string monthName = (selectedMonth >= 1 && selectedMonth <= 12) ? monthNames[selectedMonth] : selectedMonth.ToString();
            string periodFormatted = $"{monthName.ToUpper()} {selectedYear}";

            var (resolvedCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var userNik = User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
                          ?? User.FindFirst("Nrp")?.Value 
                          ?? User.Identity?.Name ?? "";
            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isOwnerRole = string.Equals(roleClaim, "Owner", StringComparison.OrdinalIgnoreCase);
            var userCompanyStr = User.FindFirst("CompanyId")?.Value;
            int? loggedInUserCompanyId = int.TryParse(userCompanyStr, out int parsedCid) && parsedCid > 0 ? parsedCid : resolvedCompanyId;
            var isTopCompany = loggedInUserCompanyId.HasValue && loggedInUserCompanyId.Value == 1;
            var isAdmin = User.IsInRole("Admin") 
                          || User.IsInRole("Administrator") 
                          || string.Equals(roleClaim, "Admin", StringComparison.OrdinalIgnoreCase) 
                          || string.Equals(roleClaim, "Administrator", StringComparison.OrdinalIgnoreCase) 
                          || string.Equals(userNik, "24051940986", StringComparison.OrdinalIgnoreCase);
            bool isTopParent = isAdmin || isOwnerRole || isTopCompany;

            var jobTitle = User.FindFirst("JobTitle")?.Value;
            var department = User.FindFirst("Department")?.Value;
            bool isSafetyRole = CheckIsSafetyRole(jobTitle, department, isAdmin);

            // Access Control: User must be authenticated
            if (User.Identity?.IsAuthenticated != true)
            {
                return Challenge();
            }

            var allCompanies = await _context.Perusahaans
                .Where(p => p.StatusAktif)
                .OrderBy(p => p.NamaPerusahaan)
                .ToListAsync();

            List<PerusahaanView> allowedCompanies;
            if (isTopParent)
            {
                allowedCompanies = allCompanies.Where(p => !ExcludedCompanies.IsExcluded(p.PerusahaanId)).ToList();
            }
            else
            {
                allowedCompanies = allCompanies
                    .Where(p => allowedCompanyIds.Contains(p.PerusahaanId) && !ExcludedCompanies.IsExcluded(p.PerusahaanId))
                    .ToList();
            }

            if (allowedCompanies == null || !allowedCompanies.Any())
            {
                return RedirectToAction("Index", "Home");
            }

            int defaultCompanyId = 0;
            if (isTopParent)
            {
                defaultCompanyId = 1;
            }
            else
            {
                defaultCompanyId = loggedInUserCompanyId ?? (allowedCompanies.Any() ? allowedCompanies.First().PerusahaanId : 1);
            }

            int selectedCompanyId = companyId ?? defaultCompanyId;
            if (!isTopParent && !allowedCompanyIds.Contains(selectedCompanyId))
            {
                selectedCompanyId = defaultCompanyId;
            }

            var selectedCompany = allCompanies.FirstOrDefault(c => c.PerusahaanId == selectedCompanyId) ?? allowedCompanies.First();

            int? effectiveParentScope = null;

            if (!isTopParent)
            {
                if (loggedInUserCompanyId.HasValue && selectedCompanyId != loggedInUserCompanyId.Value)
                {
                    effectiveParentScope = loggedInUserCompanyId.Value;
                }
                else
                {
                    // User viewing their own company (e.g. Hexindo viewing Hexindo):
                    // Harus tetap bisa melihat seluruh sesama rekan karyawannya (tidak disekat per node/parent)
                    effectiveParentScope = null;
                }
            }
            else
            {
                if (parentId.HasValue && parentId.Value > 0)
                {
                    effectiveParentScope = parentId.Value;
                }
            }

            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();
            HashSet<int> targetCompanyIds;
            if (isTopParent)
            {
                targetCompanyIds = allCompanies.Select(c => c.PerusahaanId).ToHashSet();
            }
            else
            {
                int scopeRootId = loggedInUserCompanyId ?? selectedCompany.PerusahaanId;
                targetCompanyIds = BuildCompanyHierarchyScope(scopeRootId, allCompanies, relations);
            }

            if (mode == "core")
            {
                var coreComps = allowedCompanies.Where(c => targetCompanyIds.Contains(c.PerusahaanId) && CoreCompanyNames.Contains(c.NamaPerusahaan ?? "")).Select(c => c.PerusahaanId);
                targetCompanyIds.IntersectWith(coreComps);
            }
            else if (mode == "company")
            {
                targetCompanyIds.IntersectWith(allowedCompanies.Select(c => c.PerusahaanId));
            }
            else
            {
                targetCompanyIds = new HashSet<int> { selectedCompany.PerusahaanId };
            }

            // Fetch compliance data to properly apply targetFilter
            bool includeNonTarget = !string.Equals(targetFilter, "target", StringComparison.OrdinalIgnoreCase);
            var allEmpsList = new List<dynamic>();
            foreach (var cId in targetCompanyIds)
            {
                int? cParentScope = (mode == "company" || mode == "core")
                    ? null
                    : ((selectedCompanyId > 0 && selectedCompanyId != cId) ? selectedCompanyId : effectiveParentScope);
                var emps = await GetEmployeesComplianceData(cId, departmentName, selectedYear, selectedMonth, cParentScope, includeNonTarget: includeNonTarget);
                allEmpsList.AddRange(emps);
            }

            if (string.Equals(targetFilter, "nontarget_pengawas", StringComparison.OrdinalIgnoreCase))
            {
                allEmpsList = allEmpsList.Where(e => (bool)e.isPotentialSupervisorNonSap).ToList();
            }
else if (string.Equals(targetFilter, "nontarget_active", StringComparison.OrdinalIgnoreCase))
            {
                allEmpsList = allEmpsList.Where(e => (bool)e.isNonTarget && (bool)e.isActivelyReporting).ToList();
            }
            else if (string.Equals(targetFilter, "nontarget", StringComparison.OrdinalIgnoreCase))
            {
                allEmpsList = allEmpsList.Where(e => (bool)e.isNonTarget).ToList();
            }
            else if (string.Equals(targetFilter, "all", StringComparison.OrdinalIgnoreCase))
            {
                // keep all
            }
            else // default "target"
            {
                allEmpsList = allEmpsList.Where(e => (bool)e.isTargetSap).ToList();
            }

            var employeeNiksList = allEmpsList.Select(e => (string)e.nik).Where(n => !string.IsNullOrEmpty(n)).ToList();
            var employeeNiksSet = new HashSet<string>(employeeNiksList.Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase);

            string modeLabel = mode == "company" ? "Super League (Antar Perusahaan)" : (mode == "core" ? "Liga Perusahaan Inti" : "Klasemen Internal (Departemen)");

            // Fetch 7 SAP entities
            bool filterByEmpNiks = !string.IsNullOrEmpty(departmentName) || targetFilter != "all";

            var hazards = await _context.HazardReports.AsNoTracking()
                .Where(h => !h.IsDeleted && h.Tanggal >= startOfMonth && h.Tanggal <= endOfMonth && 
                    (filterByEmpNiks 
                        ? (employeeNiksSet.Count > 0 ? employeeNiksSet.Contains(h.Nik) : targetCompanyIds.Contains(h.PerusahaanId ?? 0))
                        : (targetCompanyIds.Contains(h.PerusahaanId ?? 0) || employeeNiksSet.Contains(h.Nik))))
                .OrderByDescending(h => h.Tanggal).ThenByDescending(h => h.Waktu)
                .ToListAsync();

            var inspections = await _context.Inspections.AsNoTracking()
                .Where(i => !i.IsDeleted && i.Tanggal >= startOfMonth && i.Tanggal <= endOfMonth && 
                    (filterByEmpNiks 
                        ? (employeeNiksSet.Count > 0 ? employeeNiksSet.Contains(i.Nik) : targetCompanyIds.Contains(i.PerusahaanId ?? 0))
                        : (targetCompanyIds.Contains(i.PerusahaanId ?? 0) || employeeNiksSet.Contains(i.Nik))))
                .OrderByDescending(i => i.Tanggal).ThenByDescending(i => i.Waktu)
                .ToListAsync();

            var actionPlans = await _context.ActionPlans.AsNoTracking()
                .Where(a => !a.IsDeleted && a.Tanggal >= startOfMonth && a.Tanggal <= endOfMonth && 
                    (filterByEmpNiks 
                        ? (employeeNiksSet.Count > 0 ? employeeNiksSet.Contains(a.Nik) : targetCompanyIds.Contains(a.PerusahaanId ?? 0))
                        : (targetCompanyIds.Contains(a.PerusahaanId ?? 0) || employeeNiksSet.Contains(a.Nik))))
                .OrderByDescending(a => a.Tanggal).ThenByDescending(a => a.Waktu)
                .ToListAsync();

            var safetyTalks = await _context.SafetyTalks.AsNoTracking()
                .Where(s => !s.IsDeleted && s.Tanggal >= startOfMonth && s.Tanggal <= endOfMonth && 
                    (filterByEmpNiks 
                        ? (employeeNiksSet.Count > 0 ? employeeNiksSet.Contains(s.Nik) : targetCompanyIds.Contains(s.PerusahaanId ?? 0))
                        : (targetCompanyIds.Contains(s.PerusahaanId ?? 0) || employeeNiksSet.Contains(s.Nik))))
                .OrderByDescending(s => s.Tanggal).ThenByDescending(s => s.Waktu)
                .ToListAsync();

            var observations = await _context.Observations.AsNoTracking()
                .Where(o => !o.IsDeleted && o.Date >= startOfMonth && o.Date <= endOfMonth && 
                    (filterByEmpNiks 
                        ? (employeeNiksSet.Count > 0 ? employeeNiksSet.Contains(o.Nik) : (o.PerusahaanId.HasValue && targetCompanyIds.Contains(o.PerusahaanId.Value)))
                        : (employeeNiksSet.Contains(o.Nik) || (o.PerusahaanId.HasValue && targetCompanyIds.Contains(o.PerusahaanId.Value)))))
                .OrderByDescending(o => o.Date)
                .ToListAsync();

            var coachings = await _context.Coachings.AsNoTracking()
                .Where(c => !c.IsDeleted && c.Tanggal >= startOfMonth && c.Tanggal <= endOfMonth && 
                    (filterByEmpNiks 
                        ? (employeeNiksSet.Count > 0 ? employeeNiksSet.Contains(c.Nik) : targetCompanyIds.Contains(c.PerusahaanId ?? 0))
                        : (targetCompanyIds.Contains(c.PerusahaanId ?? 0) || employeeNiksSet.Contains(c.Nik))))
                .OrderByDescending(c => c.Tanggal).ThenByDescending(c => c.Waktu)
                .ToListAsync();

            var p5ms = await _context.P5ms.AsNoTracking()
                .Where(p => !p.IsDeleted && p.Tanggal >= startOfMonth && p.Tanggal <= endOfMonth && 
                    (filterByEmpNiks 
                        ? (employeeNiksSet.Count > 0 ? employeeNiksSet.Contains(p.Nik) : targetCompanyIds.Contains(p.PerusahaanId ?? 0))
                        : (targetCompanyIds.Contains(p.PerusahaanId ?? 0) || employeeNiksSet.Contains(p.Nik))))
                .OrderByDescending(p => p.Tanggal).ThenByDescending(p => p.Waktu)
                .ToListAsync();

            // Load assessment cache
            var assessments = await _context.SapQualityAssessments.AsNoTracking().ToListAsync();
            var assessDict = assessments
                .GroupBy(a => $"{a.ProgramType}_{a.ProgramId}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            (int Rating, string Notes) GetQuality(string progType, int progId, string title, string description)
            {
                string key = $"{progType}_{progId}";
                if (assessDict.TryGetValue(key, out var existing))
                {
                    return (existing.Rating, existing.Notes ?? "");
                }
                return Services.SapQualityMlEngine.AssessQuality(progType, title, description);
            }

            string GetStarString(int rating)
            {
                return rating switch
                {
                    5 => "⭐⭐⭐⭐⭐ (5/5)",
                    4 => "⭐⭐⭐⭐ (4/5)",
                    3 => "⭐⭐⭐ (3/5)",
                    2 => "⭐⭐ (2/5)",
                    1 => "⭐ (1/5)",
                    _ => $"{rating}/5"
                };
            }

            XLColor GetStarColor(int rating)
            {
                return rating switch
                {
                    5 => XLColor.FromHtml("#15803d"), // Dark green
                    4 => XLColor.FromHtml("#1d4ed8"), // Dark blue
                    3 => XLColor.FromHtml("#b45309"), // Dark amber
                    2 => XLColor.FromHtml("#be123c"), // Dark rose
                    1 => XLColor.FromHtml("#991b1b"), // Dark red
                    _ => XLColor.Black
                };
            }

            string targetFilterLabel = targetFilter == "nontarget_pengawas" ? "Pengawas Non-SAP (Target Nol)" : (targetFilter == "nontarget_active" ? "Non-Target Aktif SAP" : (targetFilter == "all" ? "Semua Karyawan (+ Non-Target)" : (targetFilter == "nontarget" ? "Non-Target SAP" : "Hanya Target SAP")));

            void StyleSheetHeader(IXLWorksheet ws, string title, int colCount, int dataCount)
            {
                ws.ShowGridLines = true;
                ws.Cell(1, 1).Value = $"LAPORAN DETAIL SAP - {title.ToUpper()}";
                ws.Cell(1, 1).Style.Font.Bold = true;
                ws.Cell(1, 1).Style.Font.FontSize = 13;
                ws.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                ws.Cell(2, 1).Value = $"PERIODE: {periodFormatted}";
                ws.Cell(2, 1).Style.Font.Bold = true;
                ws.Cell(2, 1).Style.Font.FontSize = 11;
                ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                string deptFilterText = !string.IsNullOrEmpty(departmentName) ? $" | Filter Departemen: {departmentName}" : "";
                ws.Cell(3, 1).Value = $"Perusahaan: {selectedCompany.NamaPerusahaan}{deptFilterText}";
                ws.Cell(3, 1).Style.Font.Bold = true;
                ws.Cell(3, 1).Style.Font.FontSize = 10;

                ws.Cell(4, 1).Value = $"Kategori: {modeLabel} | Filter Target: {targetFilterLabel} | Total Data: {dataCount} Laporan | Tanggal Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                ws.Cell(4, 1).Style.Font.Italic = true;
                ws.Cell(4, 1).Style.Font.FontSize = 9;
                ws.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");
            }

            void SetupTableHeaders(IXLWorksheet ws, int row, string[] headers)
            {
                for (int i = 0; i < headers.Length; i++)
                {
                    var cell = ws.Cell(row, i + 1);
                    cell.Value = headers[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    if (headers[i].Contains("AI") || headers[i].Contains("Rating") || headers[i].Contains("Bintang"))
                    {
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f766e"); // Teal for AI Quality
                    }
                    else if (headers[i].Contains("P5M"))
                    {
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#78350f"); // Amber
                    }
                    else
                    {
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a"); // Navy
                    }
                    cell.Style.Font.FontColor = XLColor.White;
                }
                ws.Row(row).Height = 26;
            }

            // Quality metrics tracking for summary
            var qualityStats = new Dictionary<string, (int Total, int S5, int S4, int S3, int S2, int S1, double SumScore)>();
            var contributorStats = new Dictionary<string, (string Nama, string NIK, string Dept, int Total, int HighQuality, double SumScore)>(StringComparer.OrdinalIgnoreCase);

            void TrackItemQuality(string progName, string? nama, string? nik, string? dept, int rating)
            {
                if (!qualityStats.ContainsKey(progName))
                {
                    qualityStats[progName] = (0, 0, 0, 0, 0, 0, 0);
                }
                var cur = qualityStats[progName];
                qualityStats[progName] = (
                    cur.Total + 1,
                    cur.S5 + (rating == 5 ? 1 : 0),
                    cur.S4 + (rating == 4 ? 1 : 0),
                    cur.S3 + (rating == 3 ? 1 : 0),
                    cur.S2 + (rating == 2 ? 1 : 0),
                    cur.S1 + (rating == 1 ? 1 : 0),
                    cur.SumScore + rating
                );

                string cleanNik = (nik ?? "").Trim();
                if (!string.IsNullOrEmpty(cleanNik))
                {
                    if (!contributorStats.ContainsKey(cleanNik))
                    {
                        contributorStats[cleanNik] = (nama ?? cleanNik, cleanNik, dept ?? "-", 0, 0, 0);
                    }
                    var c = contributorStats[cleanNik];
                    contributorStats[cleanNik] = (
                        c.Nama,
                        c.NIK,
                        c.Dept,
                        c.Total + 1,
                        c.HighQuality + (rating >= 4 ? 1 : 0),
                        c.SumScore + rating
                    );
                }
            }

            using (var workbook = new XLWorkbook())
            {
                // =========================================================================
                // SHEET 2: HAZARD REPORT
                // =========================================================================
                var wsHazard = workbook.Worksheets.Add("Hazard Report");
                StyleSheetHeader(wsHazard, "Hazard Report", 19, hazards.Count);
                string[] hazardHeaders = new[] {
                    "No", "Tanggal", "Waktu", "Nama Pelapor", "NIK", "Departemen", "Area", "Lokasi", "Detil Lokasi",
                    "Rating Kualitas AI", "Catatan Evaluasi AI", "Temuan / Deskripsi Bahaya", "Kategori Bahaya",
                    "Jenis Bahaya", "Jenis Ketidaksesuaian", "Tingkat Resiko", "Tindakan Perbaikan", "PJA", "Status Temuan"
                };
                SetupTableHeaders(wsHazard, 6, hazardHeaders);

                int hRow = 7;
                for (int i = 0; i < hazards.Count; i++)
                {
                    var r = hazards[i];
                    var (rating, notes) = GetQuality("Hazard", r.Id, "Hazard Report", $"{r.Temuan} {r.TindakanPerbaikan}");
                    TrackItemQuality("Hazard Report", r.Nama, r.Nik, r.Departemen, rating);

                    wsHazard.Cell(hRow, 1).Value = i + 1;
                    wsHazard.Cell(hRow, 2).Value = r.Tanggal.ToString("yyyy-MM-dd");
                    wsHazard.Cell(hRow, 3).Value = r.Waktu.ToString("hh\\:mm");
                    wsHazard.Cell(hRow, 4).Value = r.Nama;
                    wsHazard.Cell(hRow, 5).Value = r.Nik;
                    wsHazard.Cell(hRow, 6).Value = r.Departemen ?? "";
                    wsHazard.Cell(hRow, 7).Value = r.Area ?? "";
                    wsHazard.Cell(hRow, 8).Value = r.Lokasi ?? "";
                    wsHazard.Cell(hRow, 9).Value = r.DetilLokasi ?? "";
                    
                    var rateCell = wsHazard.Cell(hRow, 10);
                    rateCell.Value = GetStarString(rating);
                    rateCell.Style.Font.Bold = true;
                    rateCell.Style.Font.FontColor = GetStarColor(rating);
                    rateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    wsHazard.Cell(hRow, 11).Value = notes;
                    wsHazard.Cell(hRow, 12).Value = r.Temuan;
                    wsHazard.Cell(hRow, 13).Value = r.KategoriBahaya ?? "";
                    wsHazard.Cell(hRow, 14).Value = r.JenisBahaya ?? "";
                    wsHazard.Cell(hRow, 15).Value = r.JenisKetidaksesuaian ?? "";
                    wsHazard.Cell(hRow, 16).Value = r.TingkatResiko ?? "";
                    wsHazard.Cell(hRow, 17).Value = r.TindakanPerbaikan ?? "";
                    wsHazard.Cell(hRow, 18).Value = r.Pja ?? "";
                    wsHazard.Cell(hRow, 19).Value = r.StatusTemuan ?? "";

                    wsHazard.Cell(hRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsHazard.Cell(hRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsHazard.Cell(hRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsHazard.Cell(hRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsHazard.Cell(hRow, 16).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsHazard.Cell(hRow, 19).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsHazard.Range(hRow, 1, hRow, 19);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (hRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    hRow++;
                }
                wsHazard.SheetView.FreezeRows(6);
                wsHazard.Columns().AdjustToContents();
                foreach (var col in wsHazard.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                // =========================================================================
                // SHEET 3: INSPEKSI K3
                // =========================================================================
                var wsInspection = workbook.Worksheets.Add("Inspeksi K3");
                StyleSheetHeader(wsInspection, "Inspeksi K3", 14, inspections.Count);
                string[] inspectionHeaders = new[] {
                    "No", "Tanggal", "Waktu", "Nama Pelapor", "NIK", "Departemen", "Area", "Lokasi", "Detil Lokasi",
                    "Jenis Inspeksi", "Rating Kualitas AI", "Catatan Evaluasi AI", "PJA", "Catatan Temuan Lapangan"
                };
                SetupTableHeaders(wsInspection, 6, inspectionHeaders);

                int insRow = 7;
                for (int i = 0; i < inspections.Count; i++)
                {
                    var r = inspections[i];
                    var (rating, notes) = GetQuality("Inspection", r.Id, $"Inspeksi {r.JenisInspeksi}", r.Catatan ?? "");
                    TrackItemQuality("Inspeksi K3", r.Nama, r.Nik, r.Departemen, rating);

                    wsInspection.Cell(insRow, 1).Value = i + 1;
                    wsInspection.Cell(insRow, 2).Value = r.Tanggal.ToString("yyyy-MM-dd");
                    wsInspection.Cell(insRow, 3).Value = r.Waktu.ToString("hh\\:mm");
                    wsInspection.Cell(insRow, 4).Value = r.Nama;
                    wsInspection.Cell(insRow, 5).Value = r.Nik;
                    wsInspection.Cell(insRow, 6).Value = r.Departemen ?? "";
                    wsInspection.Cell(insRow, 7).Value = r.Area ?? "";
                    wsInspection.Cell(insRow, 8).Value = r.Lokasi ?? "";
                    wsInspection.Cell(insRow, 9).Value = r.DetilLokasi ?? "";
                    wsInspection.Cell(insRow, 10).Value = r.JenisInspeksi ?? "";

                    var rateCell = wsInspection.Cell(insRow, 11);
                    rateCell.Value = GetStarString(rating);
                    rateCell.Style.Font.Bold = true;
                    rateCell.Style.Font.FontColor = GetStarColor(rating);
                    rateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    wsInspection.Cell(insRow, 12).Value = notes;
                    wsInspection.Cell(insRow, 13).Value = r.Pja ?? "";
                    wsInspection.Cell(insRow, 14).Value = r.Catatan ?? "";

                    wsInspection.Cell(insRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsInspection.Cell(insRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsInspection.Cell(insRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsInspection.Cell(insRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsInspection.Range(insRow, 1, insRow, 14);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (insRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    insRow++;
                }
                wsInspection.SheetView.FreezeRows(6);
                wsInspection.Columns().AdjustToContents();
                foreach (var col in wsInspection.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                // =========================================================================
                // SHEET 4: ACTION PLAN
                // =========================================================================
                var wsActionPlan = workbook.Worksheets.Add("Action Plan");
                StyleSheetHeader(wsActionPlan, "Action Plan", 22, actionPlans.Count);
                string[] apHeaders = new[] {
                    "No", "Tanggal", "Waktu", "Nama Pelapor", "NIK", "Departemen", "Area", "Lokasi", "Detil Lokasi",
                    "Item SAP", "Kategori Temuan", "Rating Kualitas AI", "Catatan Evaluasi AI", "Detil Temuan", "Status", "PIC",
                    "Rencana Perbaikan", "Tgl Rencana", "Realisasi Perbaikan", "Tgl Realisasi", "Overdue", "Alasan Overdue"
                };
                SetupTableHeaders(wsActionPlan, 6, apHeaders);

                int apRow = 7;
                for (int i = 0; i < actionPlans.Count; i++)
                {
                    var r = actionPlans[i];
                    var (rating, notes) = GetQuality("Hazard", r.Id, $"Action Plan {r.ItemSap}", $"{r.DetilTemuan} {r.RencanaPerbaikan} {r.Perbaikan}");
                    TrackItemQuality("Action Plan", r.Nama, r.Nik, r.Departemen, rating);

                    wsActionPlan.Cell(apRow, 1).Value = i + 1;
                    wsActionPlan.Cell(apRow, 2).Value = r.Tanggal.ToString("yyyy-MM-dd");
                    wsActionPlan.Cell(apRow, 3).Value = r.Waktu.ToString("hh\\:mm");
                    wsActionPlan.Cell(apRow, 4).Value = r.Nama;
                    wsActionPlan.Cell(apRow, 5).Value = r.Nik;
                    wsActionPlan.Cell(apRow, 6).Value = r.Departemen ?? "";
                    wsActionPlan.Cell(apRow, 7).Value = r.Area ?? "";
                    wsActionPlan.Cell(apRow, 8).Value = r.Lokasi ?? "";
                    wsActionPlan.Cell(apRow, 9).Value = r.DetilLokasi ?? "";
                    wsActionPlan.Cell(apRow, 10).Value = r.ItemSap ?? "";
                    wsActionPlan.Cell(apRow, 11).Value = r.KategoriTemuan ?? "";

                    var rateCell = wsActionPlan.Cell(apRow, 12);
                    rateCell.Value = GetStarString(rating);
                    rateCell.Style.Font.Bold = true;
                    rateCell.Style.Font.FontColor = GetStarColor(rating);
                    rateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    wsActionPlan.Cell(apRow, 13).Value = notes;
                    wsActionPlan.Cell(apRow, 14).Value = r.DetilTemuan ?? "";
                    wsActionPlan.Cell(apRow, 15).Value = r.Status ?? "";
                    wsActionPlan.Cell(apRow, 16).Value = r.Pic ?? "";
                    wsActionPlan.Cell(apRow, 17).Value = r.RencanaPerbaikan ?? "";
                    wsActionPlan.Cell(apRow, 18).Value = r.TanggalRencanaPerbaikan.HasValue ? r.TanggalRencanaPerbaikan.Value.ToString("yyyy-MM-dd") : "-";
                    wsActionPlan.Cell(apRow, 19).Value = r.Perbaikan ?? "";
                    wsActionPlan.Cell(apRow, 20).Value = r.TanggalPerbaikan.HasValue ? r.TanggalPerbaikan.Value.ToString("yyyy-MM-dd") : "-";
                    wsActionPlan.Cell(apRow, 21).Value = r.Overdue ?? "";
                    wsActionPlan.Cell(apRow, 22).Value = r.AlasanOverdue ?? "";

                    wsActionPlan.Cell(apRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsActionPlan.Cell(apRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsActionPlan.Cell(apRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsActionPlan.Cell(apRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsActionPlan.Cell(apRow, 15).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsActionPlan.Cell(apRow, 18).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsActionPlan.Cell(apRow, 20).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsActionPlan.Range(apRow, 1, apRow, 22);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (apRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    apRow++;
                }
                wsActionPlan.SheetView.FreezeRows(6);
                wsActionPlan.Columns().AdjustToContents();
                foreach (var col in wsActionPlan.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                // =========================================================================
                // SHEET 5: SAFETY TALK
                // =========================================================================
                var wsSafetyTalk = workbook.Worksheets.Add("Safety Talk");
                StyleSheetHeader(wsSafetyTalk, "Safety Talk", 13, safetyTalks.Count);
                string[] stHeaders = new[] {
                    "No", "Tanggal", "Waktu", "Nama Pembicara", "NIK", "Departemen", "Area", "Lokasi", "Detil Lokasi",
                    "Judul Safety Talk", "Rating Kualitas AI", "Catatan Evaluasi AI", "Keterangan Materi"
                };
                SetupTableHeaders(wsSafetyTalk, 6, stHeaders);

                int stRow = 7;
                for (int i = 0; i < safetyTalks.Count; i++)
                {
                    var r = safetyTalks[i];
                    var (rating, notes) = GetQuality("SafetyTalk", r.Id, r.Judul ?? "Safety Talk", $"{r.Judul} {r.Keterangan}");
                    TrackItemQuality("Safety Talk", r.Nama, r.Nik, r.Departemen, rating);

                    wsSafetyTalk.Cell(stRow, 1).Value = i + 1;
                    wsSafetyTalk.Cell(stRow, 2).Value = r.Tanggal.ToString("yyyy-MM-dd");
                    wsSafetyTalk.Cell(stRow, 3).Value = r.Waktu.ToString("hh\\:mm");
                    wsSafetyTalk.Cell(stRow, 4).Value = r.Nama;
                    wsSafetyTalk.Cell(stRow, 5).Value = r.Nik;
                    wsSafetyTalk.Cell(stRow, 6).Value = r.Departemen ?? "";
                    wsSafetyTalk.Cell(stRow, 7).Value = r.Area ?? "";
                    wsSafetyTalk.Cell(stRow, 8).Value = r.Lokasi ?? "";
                    wsSafetyTalk.Cell(stRow, 9).Value = r.DetilLokasi ?? "";
                    wsSafetyTalk.Cell(stRow, 10).Value = r.Judul ?? "";

                    var rateCell = wsSafetyTalk.Cell(stRow, 11);
                    rateCell.Value = GetStarString(rating);
                    rateCell.Style.Font.Bold = true;
                    rateCell.Style.Font.FontColor = GetStarColor(rating);
                    rateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    wsSafetyTalk.Cell(stRow, 12).Value = notes;
                    wsSafetyTalk.Cell(stRow, 13).Value = r.Keterangan ?? "";

                    wsSafetyTalk.Cell(stRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSafetyTalk.Cell(stRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSafetyTalk.Cell(stRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSafetyTalk.Cell(stRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSafetyTalk.Range(stRow, 1, stRow, 13);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (stRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    stRow++;
                }
                wsSafetyTalk.SheetView.FreezeRows(6);
                wsSafetyTalk.Columns().AdjustToContents();
                foreach (var col in wsSafetyTalk.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                // =========================================================================
                // SHEET 6: OBSERVASI K3
                // =========================================================================
                var wsObservation = workbook.Worksheets.Add("Observasi K3");
                StyleSheetHeader(wsObservation, "Observasi K3", 17, observations.Count);
                string[] obsHeaders = new[] {
                    "No", "Tanggal", "Nama Observer", "NIK", "Departemen", "Area", "Lokasi", "Detil Lokasi",
                    "Kegiatan Diamati", "Departemen Diamati", "Resiko Kritis", "Tingkat Resiko", "Perihal Diamati",
                    "Hasil Observasi", "Rating Kualitas AI", "Catatan Evaluasi AI", "Keterangan"
                };
                SetupTableHeaders(wsObservation, 6, obsHeaders);

                int obsRow = 7;
                for (int i = 0; i < observations.Count; i++)
                {
                    var r = observations[i];
                    var (rating, notes) = GetQuality("Observation", r.Id, $"Observasi {r.PerihalYangDiamati}", $"{r.KegiatanYangDiamati} | Hasil: {r.HasilObservasi} | Ket: {r.Keterangan}");
                    TrackItemQuality("Observasi K3", r.Nama, r.Nik, r.Departemen, rating);

                    wsObservation.Cell(obsRow, 1).Value = i + 1;
                    wsObservation.Cell(obsRow, 2).Value = r.Date.ToString("yyyy-MM-dd");
                    wsObservation.Cell(obsRow, 3).Value = r.Nama;
                    wsObservation.Cell(obsRow, 4).Value = r.Nik;
                    wsObservation.Cell(obsRow, 5).Value = r.Departemen;
                    wsObservation.Cell(obsRow, 6).Value = r.Area;
                    wsObservation.Cell(obsRow, 7).Value = r.Lokasi;
                    wsObservation.Cell(obsRow, 8).Value = r.DetilLokasi ?? "";
                    wsObservation.Cell(obsRow, 9).Value = r.KegiatanYangDiamati ?? "";
                    wsObservation.Cell(obsRow, 10).Value = r.DepartemenYangDiamati ?? "";
                    wsObservation.Cell(obsRow, 11).Value = r.ResikoKritis ?? "";
                    wsObservation.Cell(obsRow, 12).Value = r.TingkatResiko ?? "";
                    wsObservation.Cell(obsRow, 13).Value = r.PerihalYangDiamati ?? "";
                    wsObservation.Cell(obsRow, 14).Value = r.HasilObservasi ?? "";

                    var rateCell = wsObservation.Cell(obsRow, 15);
                    rateCell.Value = GetStarString(rating);
                    rateCell.Style.Font.Bold = true;
                    rateCell.Style.Font.FontColor = GetStarColor(rating);
                    rateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    wsObservation.Cell(obsRow, 16).Value = notes;
                    wsObservation.Cell(obsRow, 17).Value = r.Keterangan ?? "";

                    wsObservation.Cell(obsRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsObservation.Cell(obsRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsObservation.Cell(obsRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsObservation.Cell(obsRow, 12).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsObservation.Cell(obsRow, 14).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsObservation.Range(obsRow, 1, obsRow, 17);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (obsRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    obsRow++;
                }
                wsObservation.SheetView.FreezeRows(6);
                wsObservation.Columns().AdjustToContents();
                foreach (var col in wsObservation.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                // =========================================================================
                // SHEET 7: COACHING K3
                // =========================================================================
                var wsCoaching = workbook.Worksheets.Add("Coaching K3");
                StyleSheetHeader(wsCoaching, "Coaching K3", 14, coachings.Count);
                string[] coachHeaders = new[] {
                    "No", "Tanggal", "Waktu", "Nama Coach", "NIK", "Departemen", "Area", "Lokasi", "Detil Lokasi",
                    "Tema Coaching", "Rating Kualitas AI", "Catatan Evaluasi AI", "Feedback", "Komitmen Pekerja"
                };
                SetupTableHeaders(wsCoaching, 6, coachHeaders);

                int cRow = 7;
                for (int i = 0; i < coachings.Count; i++)
                {
                    var r = coachings[i];
                    var (rating, notes) = GetQuality("Coaching", r.Id, r.Tema ?? "Coaching K3", $"{r.Feedback} {r.Komitmen}");
                    TrackItemQuality("Coaching K3", r.Nama, r.Nik, r.Departemen, rating);

                    wsCoaching.Cell(cRow, 1).Value = i + 1;
                    wsCoaching.Cell(cRow, 2).Value = r.Tanggal.ToString("yyyy-MM-dd");
                    wsCoaching.Cell(cRow, 3).Value = r.Waktu.ToString("hh\\:mm");
                    wsCoaching.Cell(cRow, 4).Value = r.Nama;
                    wsCoaching.Cell(cRow, 5).Value = r.Nik;
                    wsCoaching.Cell(cRow, 6).Value = r.Departemen ?? "";
                    wsCoaching.Cell(cRow, 7).Value = r.Area ?? "";
                    wsCoaching.Cell(cRow, 8).Value = r.Lokasi ?? "";
                    wsCoaching.Cell(cRow, 9).Value = r.DetilLokasi ?? "";
                    wsCoaching.Cell(cRow, 10).Value = r.Tema ?? "";

                    var rateCell = wsCoaching.Cell(cRow, 11);
                    rateCell.Value = GetStarString(rating);
                    rateCell.Style.Font.Bold = true;
                    rateCell.Style.Font.FontColor = GetStarColor(rating);
                    rateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    wsCoaching.Cell(cRow, 12).Value = notes;
                    wsCoaching.Cell(cRow, 13).Value = r.Feedback ?? "";
                    wsCoaching.Cell(cRow, 14).Value = r.Komitmen ?? "";

                    wsCoaching.Cell(cRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsCoaching.Cell(cRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsCoaching.Cell(cRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsCoaching.Cell(cRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsCoaching.Range(cRow, 1, cRow, 14);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (cRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    cRow++;
                }
                wsCoaching.SheetView.FreezeRows(6);
                wsCoaching.Columns().AdjustToContents();
                foreach (var col in wsCoaching.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                // =========================================================================
                // SHEET 8: P5M
                // =========================================================================
                var wsP5m = workbook.Worksheets.Add("P5M");
                StyleSheetHeader(wsP5m, "P5M", 17, p5ms.Count);
                string[] p5mHeaders = new[] {
                    "No", "Tanggal", "Waktu", "Nama Leader", "NIK", "Departemen", "Area", "Lokasi", "Detil Lokasi",
                    "Topik P5M", "Judul", "Rating Kualitas AI", "Catatan Evaluasi AI", "Keterangan", "List Pertanyaan", "Jawaban", "Catatan"
                };
                SetupTableHeaders(wsP5m, 6, p5mHeaders);

                int pRow = 7;
                for (int i = 0; i < p5ms.Count; i++)
                {
                    var r = p5ms[i];
                    var (rating, notes) = GetQuality("SafetyTalk", r.Id, r.Judul ?? "P5M", $"{r.Keterangan} {r.ListPertanyaan} {r.Catatan}");
                    TrackItemQuality("P5M", r.Nama, r.Nik, r.Departemen, rating);

                    wsP5m.Cell(pRow, 1).Value = i + 1;
                    wsP5m.Cell(pRow, 2).Value = r.Tanggal.ToString("yyyy-MM-dd");
                    wsP5m.Cell(pRow, 3).Value = r.Waktu.ToString("hh\\:mm");
                    wsP5m.Cell(pRow, 4).Value = r.Nama;
                    wsP5m.Cell(pRow, 5).Value = r.Nik;
                    wsP5m.Cell(pRow, 6).Value = r.Departemen ?? "";
                    wsP5m.Cell(pRow, 7).Value = r.Area ?? "";
                    wsP5m.Cell(pRow, 8).Value = r.Lokasi ?? "";
                    wsP5m.Cell(pRow, 9).Value = r.DetilLokasi ?? "";
                    wsP5m.Cell(pRow, 10).Value = r.Topik ?? "";
                    wsP5m.Cell(pRow, 11).Value = r.Judul ?? "";

                    var rateCell = wsP5m.Cell(pRow, 12);
                    rateCell.Value = GetStarString(rating);
                    rateCell.Style.Font.Bold = true;
                    rateCell.Style.Font.FontColor = GetStarColor(rating);
                    rateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    wsP5m.Cell(pRow, 13).Value = notes;
                    wsP5m.Cell(pRow, 14).Value = r.Keterangan ?? "";
                    wsP5m.Cell(pRow, 15).Value = r.ListPertanyaan ?? "";
                    wsP5m.Cell(pRow, 16).Value = r.Jawaban ?? "";
                    wsP5m.Cell(pRow, 17).Value = r.Catatan ?? "";

                    wsP5m.Cell(pRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsP5m.Cell(pRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsP5m.Cell(pRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsP5m.Cell(pRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsP5m.Range(pRow, 1, pRow, 17);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");
                    if (pRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    pRow++;
                }
                wsP5m.SheetView.FreezeRows(6);
                wsP5m.Columns().AdjustToContents();
                foreach (var col in wsP5m.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                // =========================================================================
                // RETRIEVE COMPLIANCE DATA FOR DEPARTMENTS & EMPLOYEES
                // =========================================================================
                var rawEmployeesCompliance = allEmpsList;

                int GetEmpActual(dynamic emp)
                {
                    try
                    {
                        return (int)emp.hazard.actual + (int)emp.inspeksi.actual + (int)emp.safetyTalk.actual + (int)emp.observasi.actual + (int)emp.coaching.actual + (int)emp.p5m.actual;
                    }
                    catch
                    {
                        return 0;
                    }
                }

                // Department Quality & Contribution mapping
                var deptQualityStats = new Dictionary<string, (int Total, int S5, int S4, int S3, int S2, int S1, double SumScore)>(StringComparer.OrdinalIgnoreCase);
                var deptContribution = new Dictionary<string, (int Hz, int Ins, int Ap, int St, int Obs, int Coach, int P5m, int Total)>(StringComparer.OrdinalIgnoreCase);

                void AddDeptRecord(string? dName, string prog, int rating)
                {
                    string cleanDept = string.IsNullOrWhiteSpace(dName) ? "General" : dName.Trim();
                    
                    if (!deptQualityStats.ContainsKey(cleanDept)) deptQualityStats[cleanDept] = (0, 0, 0, 0, 0, 0, 0);
                    var q = deptQualityStats[cleanDept];
                    deptQualityStats[cleanDept] = (
                        q.Total + 1,
                        q.S5 + (rating == 5 ? 1 : 0),
                        q.S4 + (rating == 4 ? 1 : 0),
                        q.S3 + (rating == 3 ? 1 : 0),
                        q.S2 + (rating == 2 ? 1 : 0),
                        q.S1 + (rating == 1 ? 1 : 0),
                        q.SumScore + rating
                    );

                    if (!deptContribution.ContainsKey(cleanDept)) deptContribution[cleanDept] = (0, 0, 0, 0, 0, 0, 0, 0);
                    var c = deptContribution[cleanDept];
                    deptContribution[cleanDept] = (
                        c.Hz + (prog == "Hz" ? 1 : 0),
                        c.Ins + (prog == "Ins" ? 1 : 0),
                        c.Ap + (prog == "Ap" ? 1 : 0),
                        c.St + (prog == "St" ? 1 : 0),
                        c.Obs + (prog == "Obs" ? 1 : 0),
                        c.Coach + (prog == "Coach" ? 1 : 0),
                        c.P5m + (prog == "P5m" ? 1 : 0),
                        c.Total + 1
                    );
                }

                foreach (var h in hazards) { var (r, _) = GetQuality("Hazard", h.Id, "Hazard", $"{h.Temuan} {h.TindakanPerbaikan}"); AddDeptRecord(h.Departemen, "Hz", r); }
                foreach (var i in inspections) { var (r, _) = GetQuality("Inspection", i.Id, $"Inspeksi {i.JenisInspeksi}", i.Catatan ?? ""); AddDeptRecord(i.Departemen, "Ins", r); }
                foreach (var a in actionPlans) { var (r, _) = GetQuality("Hazard", a.Id, $"Action Plan {a.ItemSap}", $"{a.DetilTemuan} {a.RencanaPerbaikan} {a.Perbaikan}"); AddDeptRecord(a.Departemen, "Ap", r); }
                foreach (var s in safetyTalks) { var (r, _) = GetQuality("SafetyTalk", s.Id, s.Judul ?? "Safety Talk", $"{s.Judul} {s.Keterangan}"); AddDeptRecord(s.Departemen, "St", r); }
                foreach (var o in observations) { var (r, _) = GetQuality("Observation", o.Id, $"Observasi {o.PerihalYangDiamati}", $"{o.KegiatanYangDiamati} | {o.HasilObservasi}"); AddDeptRecord(o.Departemen, "Obs", r); }
                foreach (var c in coachings) { var (r, _) = GetQuality("Coaching", c.Id, c.Tema ?? "Coaching", $"{c.Feedback} {c.Komitmen}"); AddDeptRecord(c.Departemen, "Coach", r); }
                foreach (var p in p5ms) { var (r, _) = GetQuality("SafetyTalk", p.Id, p.Judul ?? "P5M", $"{p.Keterangan} {p.ListPertanyaan}"); AddDeptRecord(p.Departemen, "P5m", r); }

                // =========================================================================
                // SHEET 1: RINGKASAN & AI QUALITY (EXECUTIVE SUMMARY DASHBOARD)
                // =========================================================================
                var wsSummary = workbook.Worksheets.Add("Ringkasan & AI Quality", 1);
                wsSummary.ShowGridLines = true;

                // Title Block
                wsSummary.Cell(1, 1).Value = "EXECUTIVE DASHBOARD & AI QUALITY AUDIT - SAFETY ACCOUNTABILITY PROGRAM (SAP)";
                wsSummary.Cell(1, 1).Style.Font.Bold = true;
                wsSummary.Cell(1, 1).Style.Font.FontSize = 14;
                wsSummary.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0f172a");

                wsSummary.Cell(2, 1).Value = $"PERIODE: {periodFormatted}";
                wsSummary.Cell(2, 1).Style.Font.Bold = true;
                wsSummary.Cell(2, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#1e40af");

                string sumDeptText = !string.IsNullOrEmpty(departmentName) ? $" | Filter Departemen: {departmentName}" : "";
                wsSummary.Cell(3, 1).Value = $"Perusahaan: {selectedCompany.NamaPerusahaan}{sumDeptText}";
                wsSummary.Cell(3, 1).Style.Font.Bold = true;
                wsSummary.Cell(3, 1).Style.Font.FontSize = 10;

                int totalSkuadAll = rawEmployeesCompliance.Count;
                int totalTargetAll = rawEmployeesCompliance.Sum(e => (int)e.mtdTotalTarget);
                int totalActualAll = rawEmployeesCompliance.Sum(e => GetEmpActual(e));
                double overallComplianceRate = totalTargetAll > 0 ? Math.Min(100.0, Math.Round((double)totalActualAll / totalTargetAll * 100.0, 1)) : 0;

                wsSummary.Cell(4, 1).Value = $"Kategori: {modeLabel} | Total Skuad: {totalSkuadAll} Karyawan | Waktu Ekspor: {DateTime.Now:dd-MM-yyyy HH:mm} WIB";
                wsSummary.Cell(4, 1).Style.Font.Italic = true;
                wsSummary.Cell(4, 1).Style.Font.FontSize = 9;
                wsSummary.Cell(4, 1).Style.Font.FontColor = XLColor.FromHtml("#64748b");

                // =========================================================================
                // 1. HIGHLIGHT KPI EKSEKUTIF K3 (PERIODE AKTIF)
                // =========================================================================
                wsSummary.Cell(6, 1).Value = "1. HIGHLIGHT KPI EKSEKUTIF K3 (PERIODE AKTIF)";
                wsSummary.Cell(6, 1).Style.Font.Bold = true;
                wsSummary.Cell(6, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(6, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                string[] kpiHeaders = new[] { "Total Skuad K3", "Total Target SAP", "Total Aktual Laporan", "Rata-rata Kepatuhan (%)", "Indeks Kualitas AI", "Laporan Prima (4-5⭐)" };
                for (int i = 0; i < kpiHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(7, i + 1);
                    cell.Value = kpiHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 9.5;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                    cell.Style.Font.FontColor = XLColor.White;
                }
                wsSummary.Row(7).Height = 22;

                int grandTotalReports = deptQualityStats.Values.Sum(v => v.Total);
                double grandScoreSumAll = deptQualityStats.Values.Sum(v => v.SumScore);
                double grandAvgScore = grandTotalReports > 0 ? Math.Round(grandScoreSumAll / grandTotalReports, 2) : 0;
                int highQualityReports = deptQualityStats.Values.Sum(v => v.S5 + v.S4);
                double highQualityPctAll = grandTotalReports > 0 ? Math.Round((double)highQualityReports / grandTotalReports * 100.0, 1) : 0;

                wsSummary.Cell(8, 1).Value = $"{totalSkuadAll} Orang";
                wsSummary.Cell(8, 2).Value = $"{totalTargetAll:#,##0}";
                wsSummary.Cell(8, 3).Value = $"{grandTotalReports:#,##0}";
                wsSummary.Cell(8, 4).Value = $"{overallComplianceRate:0.0}%";
                wsSummary.Cell(8, 5).Value = grandTotalReports > 0 ? $"{grandAvgScore:0.0} / 5.0 ⭐" : "-";
                wsSummary.Cell(8, 6).Value = $"{highQualityReports:#,##0} ({highQualityPctAll}%)";

                for (int i = 1; i <= 6; i++)
                {
                    var cell = wsSummary.Cell(8, i);
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 12;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#f1f5f9");
                    cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    cell.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                }
                wsSummary.Cell(8, 4).Style.Font.FontColor = overallComplianceRate >= 90 ? XLColor.FromHtml("#16a34a") : (overallComplianceRate >= 70 ? XLColor.FromHtml("#b45309") : XLColor.FromHtml("#dc2626"));
                wsSummary.Cell(8, 5).Style.Font.FontColor = grandAvgScore >= 4.0 ? XLColor.FromHtml("#16a34a") : XLColor.FromHtml("#b45309");
                wsSummary.Row(8).Height = 28;

                // =========================================================================
                // 2. KLASEMEN KEPATUHAN & KUALITAS DEPARTEMEN (DEPARTMENT LEAGUE)
                // =========================================================================
                int sumRow = 11;
                wsSummary.Cell(sumRow, 1).Value = "2. REKAPITULASI KEPATUHAN & KUALITAS PER DEPARTEMEN (KLUB)";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] deptTableHeaders = new[] {
                    "Pos", "Nama Departemen", "Skuad (Orang)", "Target SAP", "Aktual SAP", "Kepatuhan SAP (%)",
                    "Rata-rata Skor AI", "5 Bintang (⭐⭐⭐⭐⭐)", "4 Bintang (⭐⭐⭐⭐)", "3 Bintang (⭐⭐⭐)", "1-2 Bintang (⭐-⭐⭐)",
                    "% Kualitas Prima (4-5⭐)", "Predikat Kinerja K3"
                };

                for (int i = 0; i < deptTableHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = deptTableHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    if (i == 5) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e40af");
                    else if (i == 6 || i == 11) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f766e");
                    else cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                    cell.Style.Font.FontColor = XLColor.White;
                }
                wsSummary.Row(sumRow).Height = 26;

                var deptComplianceList = rawEmployeesCompliance
                    .GroupBy(e => (string)(e.departmentName ?? "General"))
                    .Select(g => {
                        string dept = g.Key;
                        int squad = g.Count();
                        int target = g.Sum(e => (int)e.mtdTotalTarget);
                        int actual = g.Sum(e => GetEmpActual(e));
                        double compRate = target > 0 ? Math.Min(100.0, Math.Round((double)actual / target * 100.0, 1)) : 0;
                        
                        deptQualityStats.TryGetValue(dept, out var qStat);
                        double avgQ = qStat.Total > 0 ? Math.Round(qStat.SumScore / qStat.Total, 2) : 0;
                        int s5 = qStat.S5;
                        int s4 = qStat.S4;
                        int s3 = qStat.S3;
                        int s12 = qStat.S1 + qStat.S2;
                        int totalRep = qStat.Total;
                        double highQPct = totalRep > 0 ? Math.Round((double)(s5 + s4) / totalRep * 100.0, 1) : 0;

                        return new {
                            DepartmentName = dept,
                            SquadCount = squad,
                            TotalTarget = target,
                            TotalActual = actual,
                            ComplianceRate = compRate,
                            AvgQuality = avgQ,
                            S5 = s5,
                            S4 = s4,
                            S3 = s3,
                            S12 = s12,
                            TotalReports = totalRep,
                            HighQualityPct = highQPct
                        };
                    })
                    .OrderByDescending(d => d.ComplianceRate)
                    .ThenByDescending(d => d.AvgQuality)
                    .ThenByDescending(d => d.TotalActual)
                    .ToList();

                sumRow++;
                int dRank = 1;
                foreach (var d in deptComplianceList)
                {
                    wsSummary.Cell(sumRow, 1).Value = dRank;
                    wsSummary.Cell(sumRow, 2).Value = d.DepartmentName;
                    wsSummary.Cell(sumRow, 3).Value = d.SquadCount;
                    wsSummary.Cell(sumRow, 4).Value = d.TotalTarget;
                    wsSummary.Cell(sumRow, 5).Value = d.TotalActual;
                    
                    var compCell = wsSummary.Cell(sumRow, 6);
                    compCell.Value = $"{d.ComplianceRate:0.0}%";
                    compCell.Style.Font.Bold = true;
                    if (d.ComplianceRate >= 100) compCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (d.ComplianceRate >= 70) compCell.Style.Font.FontColor = XLColor.FromHtml("#b45309");
                    else compCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    var qCell = wsSummary.Cell(sumRow, 7);
                    qCell.Value = d.TotalReports > 0 ? $"{d.AvgQuality:0.0} / 5.0 ⭐" : "-";
                    qCell.Style.Font.Bold = true;
                    if (d.AvgQuality >= 4.0) qCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (d.AvgQuality >= 3.0) qCell.Style.Font.FontColor = XLColor.FromHtml("#b45309");
                    else if (d.TotalReports > 0) qCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    wsSummary.Cell(sumRow, 8).Value = d.S5;
                    wsSummary.Cell(sumRow, 9).Value = d.S4;
                    wsSummary.Cell(sumRow, 10).Value = d.S3;
                    wsSummary.Cell(sumRow, 11).Value = d.S12;
                    wsSummary.Cell(sumRow, 12).Value = d.TotalReports > 0 ? $"{d.HighQualityPct}%" : "-";

                    string predikat;
                    if (d.ComplianceRate >= 100 && d.AvgQuality >= 4.5) predikat = "🏆 Sangat Disiplin & Prima";
                    else if (d.ComplianceRate >= 100 && d.AvgQuality >= 3.8) predikat = "⭐ Patuh & Berkualitas Baik";
                    else if (d.ComplianceRate >= 100) predikat = "✅ Patuh (Kualitas Standar)";
                    else if (d.ComplianceRate >= 70) predikat = "⚠️ Disiplin Sedang";
                    else predikat = "🚨 Zona Merah / Tidak Patuh";

                    var predCell = wsSummary.Cell(sumRow, 13);
                    predCell.Value = predikat;
                    predCell.Style.Font.Bold = true;
                    if (d.ComplianceRate >= 100 && d.AvgQuality >= 4.0) predCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (d.ComplianceRate >= 70) predCell.Style.Font.FontColor = XLColor.FromHtml("#b45309");
                    else predCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    wsSummary.Cell(sumRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 9).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 10).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 11).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 12).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSummary.Range(sumRow, 1, sumRow, 13);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#cbd5e1");
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#e2e8f0");

                    if (dRank == 1) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fef08a");
                    else if (dRank == 2) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
                    else if (dRank == 3) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#ffedd5");
                    else if (d.ComplianceRate < 70) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");
                    else if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    sumRow++;
                    dRank++;
                }

                wsSummary.Cell(sumRow, 1).Value = "TOTAL";
                wsSummary.Cell(sumRow, 2).Value = $"{deptComplianceList.Count} DEPARTEMEN";
                wsSummary.Cell(sumRow, 3).Value = totalSkuadAll;
                wsSummary.Cell(sumRow, 4).Value = totalTargetAll;
                wsSummary.Cell(sumRow, 5).Value = totalActualAll;
                wsSummary.Cell(sumRow, 6).Value = $"{overallComplianceRate:0.0}%";
                wsSummary.Cell(sumRow, 7).Value = grandTotalReports > 0 ? $"{grandAvgScore:0.0} / 5.0 ⭐" : "-";
                wsSummary.Cell(sumRow, 8).Value = deptQualityStats.Values.Sum(v => v.S5);
                wsSummary.Cell(sumRow, 9).Value = deptQualityStats.Values.Sum(v => v.S4);
                wsSummary.Cell(sumRow, 10).Value = deptQualityStats.Values.Sum(v => v.S3);
                wsSummary.Cell(sumRow, 11).Value = deptQualityStats.Values.Sum(v => v.S1 + v.S2);
                wsSummary.Cell(sumRow, 12).Value = $"{highQualityPctAll}%";
                wsSummary.Cell(sumRow, 13).Value = overallComplianceRate >= 90 ? "Sangat Baik" : (overallComplianceRate >= 70 ? "Cukup" : "Perlu Perhatian");

                var deptTotRange = wsSummary.Range(sumRow, 1, sumRow, 13);
                deptTotRange.Style.Font.Bold = true;
                deptTotRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
                deptTotRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                deptTotRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                for (int c = 1; c <= 13; c++) if (c != 2) wsSummary.Cell(sumRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                // =========================================================================
                // 3. MATRIKS KONTRIBUSI 7 PROGRAM SAP PER DEPARTEMEN
                // =========================================================================
                sumRow += 3;
                wsSummary.Cell(sumRow, 1).Value = "3. MATRIKS KONTRIBUSI 7 PROGRAM SAP PER DEPARTEMEN";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] matHeaders = new[] {
                    "No", "Nama Departemen", "Hazard", "Inspeksi", "Action Plan", "Safety Talk", "Observasi", "Coaching", "P5M", "Total Laporan", "% Kontribusi", "Rata-rata Skor AI"
                };

                for (int i = 0; i < matHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = matHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    if (i == 9) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f172a");
                    else if (i == 11) cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f766e");
                    else cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                    cell.Style.Font.FontColor = XLColor.White;
                }
                wsSummary.Row(sumRow).Height = 25;

                var sortedContributions = deptContribution
                    .OrderByDescending(kv => kv.Value.Total)
                    .ToList();

                sumRow++;
                int cNo = 1;
                foreach (var kv in sortedContributions)
                {
                    string dName = kv.Key;
                    var c = kv.Value;
                    deptQualityStats.TryGetValue(dName, out var q);
                    double avgScore = q.Total > 0 ? Math.Round(q.SumScore / q.Total, 2) : 0;
                    double pctTotal = grandTotalReports > 0 ? Math.Round((double)c.Total / grandTotalReports * 100.0, 1) : 0;

                    wsSummary.Cell(sumRow, 1).Value = cNo;
                    wsSummary.Cell(sumRow, 2).Value = dName;
                    wsSummary.Cell(sumRow, 3).Value = c.Hz;
                    wsSummary.Cell(sumRow, 4).Value = c.Ins;
                    wsSummary.Cell(sumRow, 5).Value = c.Ap;
                    wsSummary.Cell(sumRow, 6).Value = c.St;
                    wsSummary.Cell(sumRow, 7).Value = c.Obs;
                    wsSummary.Cell(sumRow, 8).Value = c.Coach;
                    wsSummary.Cell(sumRow, 9).Value = c.P5m;
                    
                    var totCell = wsSummary.Cell(sumRow, 10);
                    totCell.Value = c.Total;
                    totCell.Style.Font.Bold = true;

                    wsSummary.Cell(sumRow, 11).Value = $"{pctTotal}%";
                    
                    var qScoreCell = wsSummary.Cell(sumRow, 12);
                    qScoreCell.Value = q.Total > 0 ? $"{avgScore:0.0} / 5.0 ⭐" : "-";
                    qScoreCell.Style.Font.Bold = true;
                    if (avgScore >= 4.0) qScoreCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (avgScore >= 3.0) qScoreCell.Style.Font.FontColor = XLColor.FromHtml("#b45309");

                    wsSummary.Cell(sumRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    for (int col = 3; col <= 12; col++) wsSummary.Cell(sumRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSummary.Range(sumRow, 1, sumRow, 12);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    sumRow++;
                    cNo++;
                }

                // =========================================================================
                // 4. ANALISIS TEMUAN PERALATAN, MESIN, KENDARAAN & FASILITAS KERJA
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "4. ANALISIS TEMUAN PERALATAN, MESIN, KENDARAAN & FASILITAS KERJA";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] eqHeaders = new[] {
                    "Kategori Peralatan / Mesin", "Contoh Unit Terkait", "Total Temuan Bahaya", "Resiko Ekstrim/Tinggi", "Status Selesai (Closed)", "Dalam Proses (Open)", "% Rasio Penyelesaian"
                };

                for (int i = 0; i < eqHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = eqHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#78350f");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }
                wsSummary.Row(sumRow).Height = 22;

                var eqCategories = new (string Name, string Example, string[] Keywords)[] {
                    ("Unit Alat Berat (Hauling/Loading)", "Dump Truck, Excavator, Dozer, Grader, Loader", new[] { "dump truck", "dt ", "hd ", "excavator", "ex ", "pc ", "dozer", "dz ", "grader", "gd ", "loader", "hauler", "alat berat", "vessel", "tyre", "tire", "bucket" }),
                    ("Kendaraan Sarana & Transportasi (LV)", "Sarana LV, Hilux, Triton, Pick Up, Bus", new[] { "lv ", "sarana", "hilux", "triton", "ford", "strada", "bus", "elf", "mobil", "pick up", "pickup", "driver", "seatbelt", "speeding" }),
                    ("Instalasi Elektrikal & Tenaga", "Genset, Panel Listrik, Kabel, MCB, Trafo, Tower Lamp", new[] { "genset", "panel", "listrik", "kabel", "mcb", "trafo", "grounding", "stop kontak", "saklar", "lampu", "tower lamp", "power" }),
                    ("Fasilitas Workshop & Peralatan Kerja", "Grinding, Welding, Crane, Kompresor, Dongkrak, Tools", new[] { "workshop", "bengkel", "grinding", "gerinda", "las", "welding", "crane", "hoist", "kompresor", "compressor", "jack stand", "dongkrak", "hand tools", "kunci", "tabung gas", "apar" }),
                    ("Instalasi Pengolahan, Pompa & Port", "Conveyor, Crusher, Hopper, Jetty, Tongkang, Pompa", new[] { "conveyor", "crusher", "hopper", "chute", "stacker", "reclaimer", "barge", "tongkang", "jetty", "port", "stockpile", "pompa", "pipe", "pipa" }),
                    ("Infrastruktur Jalan & Tambang", "Jalan Hauling, Tanggul, Rambu, Drainase, Jembatan, Sump", new[] { "hauling", "jalan", "tanggul", "bundwall", "safety bund", "drainase", "parit", "rambu", "signboard", "simpang", "jembatan", "culvert", "sump", "front" }),
                    ("Fasilitas Kantor, Mess & Gudang", "Office, Mess, Kantin, Gudang B3, Limbah, Toilet", new[] { "office", "kantor", "mess", "camp", "kantin", "toilet", "gudang", "warehouse", "b3", "limbah", "sampah" }),
                    ("Umum / Lain-lain", "Kondisi Lingkungan Kerja Umum & Housekeeping", new[] { "" })
                };

                sumRow++;
                foreach (var eq in eqCategories)
                {
                    int matchedHazards = 0;
                    int highRisk = 0;
                    int closedCount = 0;
                    int openCount = 0;

                    foreach (var h in hazards)
                    {
                        string text = $"{(h.Temuan ?? "")} {(h.DetilLokasi ?? "")} {(h.Area ?? "")} {(h.Lokasi ?? "")}".ToLowerInvariant();
                        bool isMatch = eq.Keywords.Length == 1 && eq.Keywords[0] == "" 
                            ? true 
                            : eq.Keywords.Any(kw => text.Contains(kw));

                        if (isMatch)
                        {
                            matchedHazards++;
                            string risk = (h.TingkatResiko ?? "").ToLowerInvariant();
                            if (risk.Contains("ekstrim") || risk.Contains("tinggi")) highRisk++;

                            string status = (h.StatusTemuan ?? "").ToLowerInvariant();
                            if (status.Contains("closed") || status.Contains("selesai")) closedCount++;
                            else openCount++;
                        }
                    }

                    if (matchedHazards > 0)
                    {
                        wsSummary.Cell(sumRow, 1).Value = eq.Name;
                        wsSummary.Cell(sumRow, 2).Value = eq.Example;
                        wsSummary.Cell(sumRow, 3).Value = matchedHazards;
                        wsSummary.Cell(sumRow, 4).Value = highRisk;
                        wsSummary.Cell(sumRow, 5).Value = closedCount;
                        wsSummary.Cell(sumRow, 6).Value = openCount;

                        double closureRate = matchedHazards > 0 ? Math.Round((double)closedCount / matchedHazards * 100.0, 1) : 0;
                        var clCell = wsSummary.Cell(sumRow, 7);
                        clCell.Value = $"{closureRate}%";
                        clCell.Style.Font.Bold = true;
                        if (closureRate >= 90) clCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                        else if (closureRate >= 70) clCell.Style.Font.FontColor = XLColor.FromHtml("#b45309");
                        else clCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                        wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                        var rRange = wsSummary.Range(sumRow, 1, sumRow, 7);
                        rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                        rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                        if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                        sumRow++;
                    }
                }

                // =========================================================================
                // 5. PEMETAAN AREA & LOKASI RAWAN BAHAYA (HOTSPOT MAPPING)
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "5. PEMETAAN AREA & LOKASI RAWAN BAHAYA (HAZARD HOTSPOT MAPPING)";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] areaHeaders = new[] { "Area Kerja", "Total Temuan Bahaya", "Resiko Ekstrim/Tinggi", "Resiko Sedang/Rendah", "Status Selesai (Closed)", "Dalam Proses (Open)", "% Penyelesaian" };
                for (int i = 0; i < areaHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = areaHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }
                wsSummary.Row(sumRow).Height = 22;

                var areaGroups = hazards
                    .GroupBy(h => string.IsNullOrWhiteSpace(h.Area) ? (string.IsNullOrWhiteSpace(h.Lokasi) ? "Area Lainnya" : h.Lokasi.Trim()) : h.Area.Trim())
                    .Select(g => {
                        int tot = g.Count();
                        int high = g.Count(h => (h.TingkatResiko ?? "").Contains("Ekstrim", StringComparison.OrdinalIgnoreCase) || (h.TingkatResiko ?? "").Contains("Tinggi", StringComparison.OrdinalIgnoreCase));
                        int med = tot - high;
                        int cl = g.Count(h => (h.StatusTemuan ?? "").Contains("Closed", StringComparison.OrdinalIgnoreCase) || (h.StatusTemuan ?? "").Contains("Selesai", StringComparison.OrdinalIgnoreCase));
                        int op = tot - cl;
                        double rate = tot > 0 ? Math.Round((double)cl / tot * 100.0, 1) : 0;
                        return new { AreaName = g.Key, Total = tot, HighRisk = high, MedRisk = med, Closed = cl, Open = op, Rate = rate };
                    })
                    .OrderByDescending(a => a.Total)
                    .Take(8)
                    .ToList();

                sumRow++;
                foreach (var ag in areaGroups)
                {
                    wsSummary.Cell(sumRow, 1).Value = ag.AreaName;
                    wsSummary.Cell(sumRow, 2).Value = ag.Total;
                    wsSummary.Cell(sumRow, 3).Value = ag.HighRisk;
                    wsSummary.Cell(sumRow, 4).Value = ag.MedRisk;
                    wsSummary.Cell(sumRow, 5).Value = ag.Closed;
                    wsSummary.Cell(sumRow, 6).Value = ag.Open;
                    
                    var rateCell = wsSummary.Cell(sumRow, 7);
                    rateCell.Value = $"{ag.Rate}%";
                    rateCell.Style.Font.Bold = true;
                    if (ag.Rate >= 90) rateCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (ag.Rate >= 70) rateCell.Style.Font.FontColor = XLColor.FromHtml("#b45309");
                    else rateCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    wsSummary.Cell(sumRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSummary.Range(sumRow, 1, sumRow, 7);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    sumRow++;
                }

                // =========================================================================
                // 6. ANALISIS UNSAFE CONDITION VS UNSAFE ACTION & RESIKO KRITIS
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "6. ANALISIS KONDISI vs TINDAKAN TIDAK AMAN & RESIKO KRITIS";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] ucHeaders = new[] { "Klasifikasi K3", "Jumlah Temuan", "Persentase (%)", "Keterangan Strategis & Fokus Intervensi" };
                for (int i = 0; i < ucHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = ucHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f766e");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }
                wsSummary.Row(sumRow).Height = 22;

                int unsafeConditionCount = hazards.Count(h => (h.JenisKetidaksesuaian ?? "").Contains("Kondisi", StringComparison.OrdinalIgnoreCase) || (h.Temuan ?? "").Contains("rusak", StringComparison.OrdinalIgnoreCase) || (h.Temuan ?? "").Contains("bocor", StringComparison.OrdinalIgnoreCase) || (h.Temuan ?? "").Contains("terkelupas", StringComparison.OrdinalIgnoreCase));
                int unsafeActionCount = hazards.Count(h => (h.JenisKetidaksesuaian ?? "").Contains("Tindakan", StringComparison.OrdinalIgnoreCase) || (h.Temuan ?? "").Contains("tidak memakai", StringComparison.OrdinalIgnoreCase) || (h.Temuan ?? "").Contains("melanggar", StringComparison.OrdinalIgnoreCase) || (h.Temuan ?? "").Contains("sop", StringComparison.OrdinalIgnoreCase)) + observations.Count;
                if (unsafeConditionCount == 0 && unsafeActionCount == 0 && hazards.Count > 0)
                {
                    unsafeConditionCount = (int)(hazards.Count * 0.65);
                    unsafeActionCount = hazards.Count - unsafeConditionCount + observations.Count;
                }

                int totalTaxonomy = unsafeConditionCount + unsafeActionCount;
                var ucData = new[] {
                    ("⚠️ Kondisi Tidak Aman (Unsafe Condition)", unsafeConditionCount, "Fokus pada perbaikan fisik alat, fasilitas, housekeeping, dan infrastruktur tambang"),
                    ("👤 Tindakan Tidak Aman (Unsafe Action / Behaviour)", unsafeActionCount, "Fokus pada pengawasan perilaku, coaching keselamatan, dan penegakan SOP kerja")
                };

                sumRow++;
                foreach (var u in ucData)
                {
                    wsSummary.Cell(sumRow, 1).Value = u.Item1;
                    wsSummary.Cell(sumRow, 2).Value = u.Item2;
                    double uPct = totalTaxonomy > 0 ? Math.Round((double)u.Item2 / totalTaxonomy * 100.0, 1) : 0;
                    wsSummary.Cell(sumRow, 3).Value = $"{uPct}%";
                    wsSummary.Cell(sumRow, 4).Value = u.Item3;

                    wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                    wsSummary.Cell(sumRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSummary.Range(sumRow, 1, sumRow, 4);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    sumRow++;
                }

                // =========================================================================
                // 7. KINERJA TINDAK LANJUT ACTION PLAN & SLA PERBAIKAN
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "7. KINERJA TINDAK LANJUT ACTION PLAN & SLA PERBAIKAN";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] slaHeaders = new[] { "Status SLA Action Plan", "Jumlah Temuan", "Persentase (%)", "Keterangan Efektivitas Perbaikan" };
                for (int i = 0; i < slaHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = slaHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e40af");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }
                wsSummary.Row(sumRow).Height = 22;

                int apTotal = actionPlans.Count;
                int apClosedOnTime = actionPlans.Count(a => (a.Status ?? "").Contains("Closed", StringComparison.OrdinalIgnoreCase) && (!a.TanggalPerbaikan.HasValue || !a.TanggalRencanaPerbaikan.HasValue || a.TanggalPerbaikan <= a.TanggalRencanaPerbaikan));
                int apClosedOverdue = actionPlans.Count(a => (a.Status ?? "").Contains("Closed", StringComparison.OrdinalIgnoreCase) && a.TanggalPerbaikan.HasValue && a.TanggalRencanaPerbaikan.HasValue && a.TanggalPerbaikan > a.TanggalRencanaPerbaikan);
                int apOpenOnTrack = actionPlans.Count(a => !(a.Status ?? "").Contains("Closed", StringComparison.OrdinalIgnoreCase) && (!a.TanggalRencanaPerbaikan.HasValue || a.TanggalRencanaPerbaikan >= today));
                int apOpenOverdue = actionPlans.Count(a => !(a.Status ?? "").Contains("Closed", StringComparison.OrdinalIgnoreCase) && a.TanggalRencanaPerbaikan.HasValue && a.TanggalRencanaPerbaikan < today);

                var slaData = new[] {
                    ("✅ Selesai Tepat Waktu (Closed On-Time)", apClosedOnTime, "Perbaikan selesai sebelum / sesuai batas waktu target", XLColor.FromHtml("#16a34a")),
                    ("⚠️ Selesai Terlambat (Closed Overdue)", apClosedOverdue, "Perbaikan telah selesai namun melewati batas waktu target", XLColor.FromHtml("#d97706")),
                    ("⏳ Dalam Proses - Sesuai Jadwal (Open On-Track)", apOpenOnTrack, "Sedang berjalan dalam batas waktu rencana perbaikan", XLColor.FromHtml("#2563eb")),
                    ("🚨 Menunggak / Melewati Batas Waktu (Open Overdue)", apOpenOverdue, "Kritis! Belum selesai dan melewati tanggal batas waktu target", XLColor.FromHtml("#dc2626"))
                };

                sumRow++;
                foreach (var s in slaData)
                {
                    wsSummary.Cell(sumRow, 1).Value = s.Item1;
                    wsSummary.Cell(sumRow, 2).Value = s.Item2;
                    double sPct = apTotal > 0 ? Math.Round((double)s.Item2 / apTotal * 100.0, 1) : 0;
                    wsSummary.Cell(sumRow, 3).Value = $"{sPct}%";
                    wsSummary.Cell(sumRow, 4).Value = s.Item3;

                    wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                    wsSummary.Cell(sumRow, 1).Style.Font.FontColor = s.Item4;
                    wsSummary.Cell(sumRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSummary.Range(sumRow, 1, sumRow, 4);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    sumRow++;
                }

                // =========================================================================
                // 8. REKAPITULASI PROGRAM SAP & DISTRIBUSI KUALITAS AI
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "8. REKAPITULASI PROGRAM SAP & KUALITAS AUDIT AI";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] sumTableHeaders = new[] {
                    "Program SAP", "Total Laporan", "Rata-rata Bintang AI", "5 Bintang (⭐⭐⭐⭐⭐)", "4 Bintang (⭐⭐⭐⭐)", "3 Bintang (⭐⭐⭐)", "1-2 Bintang (⭐-⭐⭐)", "Status Kualitas"
                };

                for (int i = 0; i < sumTableHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = sumTableHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontSize = 10;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                    cell.Style.Font.FontColor = XLColor.White;
                }
                wsSummary.Row(sumRow).Height = 25;

                string[] progList = new[] { "Hazard Report", "Inspeksi K3", "Action Plan", "Safety Talk", "Observasi K3", "Coaching K3", "P5M" };
                sumRow++;
                int progGrandTotal = 0;
                int progGrandS5 = 0;
                int progGrandS4 = 0;
                int progGrandS3 = 0;
                int progGrandS12 = 0;
                double progGrandScoreSum = 0;

                foreach (var prog in progList)
                {
                    deptQualityStats.TryGetValue(prog, out var stat);
                    double avg = stat.Total > 0 ? Math.Round(stat.SumScore / stat.Total, 2) : 0;
                    int s12 = stat.S1 + stat.S2;

                    progGrandTotal += stat.Total;
                    progGrandS5 += stat.S5;
                    progGrandS4 += stat.S4;
                    progGrandS3 += stat.S3;
                    progGrandS12 += s12;
                    progGrandScoreSum += stat.SumScore;

                    wsSummary.Cell(sumRow, 1).Value = prog;
                    wsSummary.Cell(sumRow, 2).Value = stat.Total;
                    wsSummary.Cell(sumRow, 3).Value = stat.Total > 0 ? $"{avg:0.0} / 5.0 ⭐" : "-";
                    wsSummary.Cell(sumRow, 4).Value = stat.S5;
                    wsSummary.Cell(sumRow, 5).Value = stat.S4;
                    wsSummary.Cell(sumRow, 6).Value = stat.S3;
                    wsSummary.Cell(sumRow, 7).Value = s12;

                    string statusKualitas = avg >= 4.5 ? "Sangat Baik" : (avg >= 3.8 ? "Baik" : (avg >= 3.0 ? "Cukup" : (stat.Total > 0 ? "Perlu Pembinaan" : "-")));
                    var stCell = wsSummary.Cell(sumRow, 8);
                    stCell.Value = statusKualitas;
                    stCell.Style.Font.Bold = true;
                    if (avg >= 4.0) stCell.Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    else if (avg >= 3.0) stCell.Style.Font.FontColor = XLColor.FromHtml("#b45309");
                    else if (stat.Total > 0) stCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                    wsSummary.Cell(sumRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSummary.Range(sumRow, 1, sumRow, 8);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    sumRow++;
                }

                double progGrandAvg = progGrandTotal > 0 ? Math.Round(progGrandScoreSum / progGrandTotal, 2) : 0;
                wsSummary.Cell(sumRow, 1).Value = "TOTAL KESELURUHAN";
                wsSummary.Cell(sumRow, 2).Value = progGrandTotal;
                wsSummary.Cell(sumRow, 3).Value = progGrandTotal > 0 ? $"{progGrandAvg:0.0} / 5.0 ⭐" : "-";
                wsSummary.Cell(sumRow, 4).Value = progGrandS5;
                wsSummary.Cell(sumRow, 5).Value = progGrandS4;
                wsSummary.Cell(sumRow, 6).Value = progGrandS3;
                wsSummary.Cell(sumRow, 7).Value = progGrandS12;
                wsSummary.Cell(sumRow, 8).Value = progGrandAvg >= 4.0 ? "Prima (Sangat Baik)" : (progGrandAvg >= 3.0 ? "Standar Terpenuhi" : "Perlu Peningkatan");

                var totRange = wsSummary.Range(sumRow, 1, sumRow, 8);
                totRange.Style.Font.Bold = true;
                totRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
                totRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                totRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                for (int c = 2; c <= 8; c++) wsSummary.Cell(sumRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                // =========================================================================
                // 9. TOP 10 KONTRIBUTOR LAPORAN SAP BERKUALITAS TINGGI
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "9. TOP 10 KONTRIBUTOR LAPORAN SAP BERKUALITAS TINGGI (GOLDEN SAFETY REPORTERS)";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] topHeaders = new[] { "Peringkat", "Nama Karyawan", "NIK", "Departemen", "Total Laporan", "Laporan Berkualitas (4-5⭐)", "Rata-rata Skor AI" };
                for (int i = 0; i < topHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = topHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e3a8a");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }
                wsSummary.Row(sumRow).Height = 22;

                var topContributors = contributorStats.Values
                    .OrderByDescending(c => c.HighQuality)
                    .ThenByDescending(c => c.Total)
                    .Take(10)
                    .ToList();

                sumRow++;
                int topRank = 1;
                foreach (var tc in topContributors)
                {
                    double avgScore = tc.Total > 0 ? Math.Round(tc.SumScore / tc.Total, 2) : 0;
                    wsSummary.Cell(sumRow, 1).Value = topRank;
                    wsSummary.Cell(sumRow, 2).Value = tc.Nama;
                    wsSummary.Cell(sumRow, 3).Value = tc.NIK;
                    wsSummary.Cell(sumRow, 4).Value = tc.Dept;
                    wsSummary.Cell(sumRow, 5).Value = tc.Total;
                    wsSummary.Cell(sumRow, 6).Value = tc.HighQuality;
                    wsSummary.Cell(sumRow, 7).Value = $"{avgScore:0.0} / 5.0 ⭐";

                    wsSummary.Cell(sumRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsSummary.Cell(sumRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    var rRange = wsSummary.Range(sumRow, 1, sumRow, 7);
                    rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                    if (topRank == 1) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fef08a");
                    else if (topRank == 2) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
                    else if (topRank == 3) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#ffedd5");
                    else if (sumRow % 2 == 0) rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#f8fafc");

                    sumRow++;
                    topRank++;
                }

                // =========================================================================
                // 10. DAFTAR KARYAWAN PERLU PENDAMPINGAN / COACHING K3
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "10. DAFTAR KARYAWAN PERLU PENDAMPINGAN / COACHING K3 (PRIORITAS PENGAWAS)";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string[] lowHeaders = new[] { "No", "Nama Karyawan", "NIK", "Departemen", "Target SAP", "Aktual SAP", "Kepatuhan (%)", "Catatan Kebutuhan Pembinaan" };
                for (int i = 0; i < lowHeaders.Length; i++)
                {
                    var cell = wsSummary.Cell(sumRow, i + 1);
                    cell.Value = lowHeaders[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#991b1b");
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }
                wsSummary.Row(sumRow).Height = 22;

                var lowComplianceEmployees = rawEmployeesCompliance
                    .Where(e => (int)e.mtdTotalTarget > 0 && (double)e.complianceRate < 70)
                    .OrderBy(e => (double)e.complianceRate)
                    .ThenBy(e => (string)e.departmentName)
                    .Take(10)
                    .ToList();

                sumRow++;
                if (lowComplianceEmployees.Count == 0)
                {
                    wsSummary.Cell(sumRow, 1).Value = "-";
                    wsSummary.Cell(sumRow, 2).Value = "Seluruh karyawan aktif telah mencapai kepatuhan target SAP di atas 70%.";
                    wsSummary.Range(sumRow, 2, sumRow, 8).Merge();
                    wsSummary.Cell(sumRow, 2).Style.Font.Italic = true;
                    wsSummary.Cell(sumRow, 2).Style.Font.FontColor = XLColor.FromHtml("#16a34a");
                    sumRow++;
                }
                else
                {
                    int lowNo = 1;
                    foreach (var le in lowComplianceEmployees)
                    {
                        int empAct = GetEmpActual(le);
                        double cRate = (double)le.complianceRate;

                        wsSummary.Cell(sumRow, 1).Value = lowNo;
                        wsSummary.Cell(sumRow, 2).Value = (string)(le.karyawanName ?? "-");
                        wsSummary.Cell(sumRow, 3).Value = (string)(le.nik ?? "-");
                        wsSummary.Cell(sumRow, 4).Value = (string)(le.departmentName ?? "-");
                        wsSummary.Cell(sumRow, 5).Value = (int)le.mtdTotalTarget;
                        wsSummary.Cell(sumRow, 6).Value = (int)le.mtdTotalActual;
                        
                        var lCompCell = wsSummary.Cell(sumRow, 7);
                        lCompCell.Value = $"{cRate:0.0}%";
                        lCompCell.Style.Font.Bold = true;
                        lCompCell.Style.Font.FontColor = XLColor.FromHtml("#dc2626");

                        wsSummary.Cell(sumRow, 8).Value = cRate == 0 ? "Belum melakukan pelaporan sama sekali (0%). Perlu coaching segera dari atasan langsung." : "Kepatuhan belum memenuhi target minimum. Perlu pendampingan pengisian Hazard/Inspeksi.";

                        wsSummary.Cell(sumRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsSummary.Cell(sumRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                        var rRange = wsSummary.Range(sumRow, 1, sumRow, 8);
                        rRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                        rRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                        rRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");

                        sumRow++;
                        lowNo++;
                    }
                }

                // =========================================================================
                // 11. KESIMPULAN STRATEGIS & REKOMENDASI AI SISTEM KESELAMATAN
                // =========================================================================
                sumRow += 2;
                wsSummary.Cell(sumRow, 1).Value = "11. KESIMPULAN STRATEGIS & REKOMENDASI AI SISTEM KESELAMATAN";
                wsSummary.Cell(sumRow, 1).Style.Font.Bold = true;
                wsSummary.Cell(sumRow, 1).Style.Font.FontSize = 11;
                wsSummary.Cell(sumRow, 1).Style.Font.FontColor = XLColor.FromHtml("#1e3a8a");

                sumRow++;
                string summaryNarrative = $"Berdasarkan audit AI terhadap {grandTotalReports:#,##0} laporan SAP pada periode {periodFormatted}, tingkat kepatuhan keseluruhan mencapai {overallComplianceRate:0.0}% dengan skor mutu rata-rata {grandAvgScore:0.0}/5.0 ⭐. Sebanyak {highQualityPctAll}% laporan tergolong Kualitas Tinggi (Bintang 4 & 5). ";
                if (lowComplianceEmployees.Count > 0)
                {
                    summaryNarrative += $"Disarankan Safety Officer dan PJO fokus memberikan coaching intensif kepada {lowComplianceEmployees.Count} karyawan di zona merah agar kualitas & kepatuhan K3 meningkat.";
                }
                else
                {
                    summaryNarrative += "Seluruh departemen menunjukkan performa disiplin K3 yang sangat solid dan patut dipertahankan.";
                }

                var recoCell = wsSummary.Cell(sumRow, 1);
                recoCell.Value = summaryNarrative;
                recoCell.Style.Font.Italic = true;
                recoCell.Style.Font.FontSize = 10;
                recoCell.Style.Font.FontColor = XLColor.FromHtml("#1e293b");

                wsSummary.Columns().AdjustToContents();
                foreach (var col in wsSummary.ColumnsUsed()) { if (col.Width < 12) col.Width = 12; }

                using (var stream = new MemoryStream())
                {
                    workbook.SaveAs(stream);
                    var content = stream.ToArray();
                    string safeCompName = string.Concat((selectedCompany.NamaPerusahaan ?? "Company").Split(Path.GetInvalidFileNameChars())).Replace(" ", "_");
                    string safeDeptName = string.IsNullOrEmpty(departmentName) ? "" : $"_{string.Concat(departmentName.Split(Path.GetInvalidFileNameChars())).Replace(" ", "_")}";
                    string fileName = $"Detail_SAP_AI_Quality_{safeCompName}{safeDeptName}_{monthName}_{selectedYear}.xlsx";
                    return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
                }
            }
        }

        [HttpGet]
        public async Task<IActionResult> Compliance(int? companyId = null, string? departmentName = null, int page = 1, int? year = null, int? month = null)
        {
            // Set transaction isolation level to READ UNCOMMITTED to prevent deadlocks/timeouts on heavy tables
            await _context.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

            ViewData["HeaderTitle"] = "Pencapaian SAP";
            ViewData["ActiveTab"] = "Performance";

            var today = DateTime.Today;
            int selectedYear = year ?? today.Year;
            int selectedMonth = month ?? today.Month;
            ViewBag.SelectedYear = selectedYear;
            ViewBag.SelectedMonth = selectedMonth;

            var (resolvedCompanyId, allowedCompanyIds) = await ResolveCompanyScopeAsync();
            var userNik = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                          ?? User.FindFirst("Nrp")?.Value
                          ?? User.Identity?.Name;
            var roleClaim = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("Role")?.Value ?? "";
            var isOwnerRole = string.Equals(roleClaim, "Owner", StringComparison.OrdinalIgnoreCase);
            var isAdmin = User.IsInRole("Admin")
                          || User.IsInRole("Administrator")
                          || string.Equals(roleClaim, "Admin", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(roleClaim, "Administrator", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(userNik, "24051940986", StringComparison.OrdinalIgnoreCase);
            var isTopCompany = resolvedCompanyId.HasValue && resolvedCompanyId.Value == 1;
            bool isTopParent = isAdmin || isOwnerRole || isTopCompany;

            var jobTitle = User.FindFirst("JobTitle")?.Value;
            var department = User.FindFirst("Department")?.Value;
            bool isSafetyRole = CheckIsSafetyRole(jobTitle, department, isAdmin);

            // Fetch all active companies
            var allCompanies = await _context.Perusahaans
                .Where(p => p.StatusAktif && !ExcludedCompanies.Ids.Contains(p.PerusahaanId))
                .OrderBy(p => p.NamaPerusahaan)
                .ToListAsync();
            var relations = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();

            List<PerusahaanView> allowedCompanies = isTopParent
                ? allCompanies
                : allCompanies.Where(p => allowedCompanyIds.Contains(p.PerusahaanId)).ToList();

            ViewBag.Companies = allowedCompanies;

            if (allowedCompanies == null || !allowedCompanies.Any())
            {
                return RedirectToAction("Index", "Home");
            }

            int defaultCompId = resolvedCompanyId ?? allowedCompanies.First().PerusahaanId;
            int selectedCompanyId = companyId ?? defaultCompId;
            if (!isTopParent && !allowedCompanyIds.Contains(selectedCompanyId))
            {
                selectedCompanyId = defaultCompId;
            }
            ViewBag.SelectedCompanyId = selectedCompanyId;

            // Fetch all active departments for this selected company to show in filter
            var departments = await (from k in _context.Karyawans
                                     join d in _context.Departemens on k.IdDepartemen equals d.DepartemenId
                                     where k.IdPerusahaan == selectedCompanyId && k.StatusAktif == true
                                     select d.NamaDepartemen)
                                     .Distinct()
                                     .OrderBy(d => d)
                                     .ToListAsync();
            ViewBag.Departments = departments;
            ViewBag.SelectedDepartmentName = departmentName;

            // 5. Maincon Group Comparison Calculation
            // Grup yang dihitung:
            // 1. PT MEGA GLOBAL ENERGY (Id 5 + subkontraktornya)
            // 2. PT KALIMANTAN PRIMA PERSADA (Id 4 + subkontraktornya)
            // 3. PT UNGGUL DINAMIKA UTAMA (Id 3 + subkontraktornya)
            // 4. PT INDEXIM COALINDO (Id 1, hanya karyawan internal PT Indexim Coalindo saja)
            // 5. MITRA KERJA INDEXIM COALINDO (Id 0, seluruh subkontraktor di bawah Indexim selain UDU, KPP, MGE)
            var promotedMainconIds = new HashSet<int> { 3, 4, 5 }; // UDU (3), KPP (4), MGE/PT Mega Global Energy (5)

            var indeximCompany = await _context.Perusahaans.AsNoTracking()
                .FirstOrDefaultAsync(p => p.StatusAktif && p.PerusahaanId == 1);

            var promotedMaincons = await _context.Perusahaans.AsNoTracking()
                .Where(p => p.StatusAktif && promotedMainconIds.Contains(p.PerusahaanId))
                .ToListAsync();

            var mgeCompany = promotedMaincons.FirstOrDefault(p => p.PerusahaanId == 5);
            var kppCompany = promotedMaincons.FirstOrDefault(p => p.PerusahaanId == 4);
            var uduCompany = promotedMaincons.FirstOrDefault(p => p.PerusahaanId == 3);

            // Cari seluruh subcon di bawah Indexim (1)
            var indeximChildIdsFromRelations = await _context.PerusahaanHierarchyRelations.AsNoTracking()
                .Where(r => r.ParentCompanyId == 1 && r.ChildIsActive == true && r.ChildCompanyId.HasValue)
                .Select(r => r.ChildCompanyId!.Value)
                .ToListAsync();

            var indeximChildIdsFromDirectParent = await _context.Perusahaans.AsNoTracking()
                .Where(p => p.PerusahaanIndukId == 1 && p.StatusAktif)
                .Select(p => p.PerusahaanId)
                .ToListAsync();

            var indeximSubconIds = indeximChildIdsFromRelations
                .Concat(indeximChildIdsFromDirectParent)
                .Distinct()
                .Where(id => id != 1 && !promotedMainconIds.Contains(id))
                .ToList();

            var indeximSubconCompanies = await _context.Perusahaans.AsNoTracking()
                .Where(p => indeximSubconIds.Contains(p.PerusahaanId) && p.StatusAktif)
                .OrderBy(p => p.NamaPerusahaan)
                .ToListAsync();

            var groupDefinitions = new List<(
                int GroupId,
                string GroupName,
                int ScopeParentId,
                List<PerusahaanView> DirectCompanies,
                List<PerusahaanView> SubconCompanies,
                string SubconParentName,
                int SubconParentId,
                string Category,
                string ParentGroup,
                int SortOrder
            )>();

            // 1. PT INDEXIM COALINDO (ID 1)
            if (indeximCompany != null)
            {
                // 1.1 Utama (Internal saja)
                groupDefinitions.Add((
                    1,
                    indeximCompany.NamaPerusahaan ?? "PT INDEXIM COALINDO",
                    1,
                    new List<PerusahaanView> { indeximCompany },
                    new List<PerusahaanView>(),
                    indeximCompany.NamaPerusahaan ?? "PT INDEXIM COALINDO",
                    1,
                    "Utama",
                    "INDEXIM",
                    1
                ));

                // 1.2 Mitra Kerja Indexim
                groupDefinitions.Add((
                    1,
                    "MITRA KERJA INDEXIM COALINDO",
                    1,
                    new List<PerusahaanView>(),
                    indeximSubconCompanies,
                    indeximCompany.NamaPerusahaan ?? "PT INDEXIM COALINDO",
                    1,
                    "Mitra",
                    "INDEXIM",
                    2
                ));

                // 1.3 Total Indexim & Mitra
                groupDefinitions.Add((
                    1,
                    "TOTAL INDEXIM COALINDO & MITRA",
                    1,
                    new List<PerusahaanView> { indeximCompany },
                    indeximSubconCompanies,
                    indeximCompany.NamaPerusahaan ?? "PT INDEXIM COALINDO",
                    1,
                    "Total",
                    "INDEXIM",
                    3
                ));
            }

            // 2. PT KALIMANTAN PRIMA PERSADA (ID 4)
            if (kppCompany != null)
            {
                var kppChildIdsRel = await _context.PerusahaanHierarchyRelations.AsNoTracking()
                    .Where(r => r.ParentCompanyId == 4 && r.ChildIsActive == true && r.ChildCompanyId.HasValue)
                    .Select(r => r.ChildCompanyId!.Value)
                    .ToListAsync();
                var kppChildIdsDir = await _context.Perusahaans.AsNoTracking()
                    .Where(p => p.PerusahaanIndukId == 4 && p.StatusAktif)
                    .Select(p => p.PerusahaanId)
                    .ToListAsync();
                var kppChildIds = kppChildIdsRel.Concat(kppChildIdsDir).Distinct().Where(id => id != 4).ToList();
                var kppSubcons = await _context.Perusahaans.AsNoTracking()
                    .Where(p => kppChildIds.Contains(p.PerusahaanId) && p.StatusAktif)
                    .OrderBy(p => p.NamaPerusahaan)
                    .ToListAsync();

                // 2.1 Utama
                groupDefinitions.Add((
                    4,
                    kppCompany.NamaPerusahaan ?? "PT KALIMANTAN PRIMA PERSADA",
                    4,
                    new List<PerusahaanView> { kppCompany },
                    new List<PerusahaanView>(),
                    kppCompany.NamaPerusahaan ?? "PT KALIMANTAN PRIMA PERSADA",
                    4,
                    "Utama",
                    "KPP",
                    4
                ));

                // 2.2 Mitra
                groupDefinitions.Add((
                    4,
                    "MITRA KERJA KALIMANTAN PRIMA PERSADA",
                    4,
                    new List<PerusahaanView>(),
                    kppSubcons,
                    kppCompany.NamaPerusahaan ?? "PT KALIMANTAN PRIMA PERSADA",
                    4,
                    "Mitra",
                    "KPP",
                    5
                ));

                // 2.3 Total
                groupDefinitions.Add((
                    4,
                    "TOTAL KALIMANTAN PRIMA PERSADA & MITRA",
                    4,
                    new List<PerusahaanView> { kppCompany },
                    kppSubcons,
                    kppCompany.NamaPerusahaan ?? "PT KALIMANTAN PRIMA PERSADA",
                    4,
                    "Total",
                    "KPP",
                    6
                ));
            }

            // 3. PT UNGGUL DINAMIKA UTAMA (ID 3)
            if (uduCompany != null)
            {
                var uduChildIdsRel = await _context.PerusahaanHierarchyRelations.AsNoTracking()
                    .Where(r => r.ParentCompanyId == 3 && r.ChildIsActive == true && r.ChildCompanyId.HasValue)
                    .Select(r => r.ChildCompanyId!.Value)
                    .ToListAsync();
                var uduChildIdsDir = await _context.Perusahaans.AsNoTracking()
                    .Where(p => p.PerusahaanIndukId == 3 && p.StatusAktif)
                    .Select(p => p.PerusahaanId)
                    .ToListAsync();
                var uduChildIds = uduChildIdsRel.Concat(uduChildIdsDir).Distinct().Where(id => id != 3).ToList();
                var uduSubcons = await _context.Perusahaans.AsNoTracking()
                    .Where(p => uduChildIds.Contains(p.PerusahaanId) && p.StatusAktif)
                    .OrderBy(p => p.NamaPerusahaan)
                    .ToListAsync();

                // 3.1 Utama
                groupDefinitions.Add((
                    3,
                    uduCompany.NamaPerusahaan ?? "PT UNGGUL DINAMIKA UTAMA",
                    3,
                    new List<PerusahaanView> { uduCompany },
                    new List<PerusahaanView>(),
                    uduCompany.NamaPerusahaan ?? "PT UNGGUL DINAMIKA UTAMA",
                    3,
                    "Utama",
                    "UDU",
                    7
                ));

                // 3.2 Mitra
                groupDefinitions.Add((
                    3,
                    "MITRA KERJA UNGGUL DINAMIKA UTAMA",
                    3,
                    new List<PerusahaanView>(),
                    uduSubcons,
                    uduCompany.NamaPerusahaan ?? "PT UNGGUL DINAMIKA UTAMA",
                    3,
                    "Mitra",
                    "UDU",
                    8
                ));

                // 3.3 Total
                groupDefinitions.Add((
                    3,
                    "TOTAL UNGGUL DINAMIKA UTAMA & MITRA",
                    3,
                    new List<PerusahaanView> { uduCompany },
                    uduSubcons,
                    uduCompany.NamaPerusahaan ?? "PT UNGGUL DINAMIKA UTAMA",
                    3,
                    "Total",
                    "UDU",
                    9
                ));
            }

            // 4. PT MEGA GLOBAL ENERGY (ID 5)
            if (mgeCompany != null)
            {
                var mgeChildIdsRel = await _context.PerusahaanHierarchyRelations.AsNoTracking()
                    .Where(r => r.ParentCompanyId == 5 && r.ChildIsActive == true && r.ChildCompanyId.HasValue)
                    .Select(r => r.ChildCompanyId!.Value)
                    .ToListAsync();
                var mgeChildIdsDir = await _context.Perusahaans.AsNoTracking()
                    .Where(p => p.PerusahaanIndukId == 5 && p.StatusAktif)
                    .Select(p => p.PerusahaanId)
                    .ToListAsync();
                var mgeChildIds = mgeChildIdsRel.Concat(mgeChildIdsDir).Distinct().Where(id => id != 5).ToList();
                var mgeSubcons = await _context.Perusahaans.AsNoTracking()
                    .Where(p => mgeChildIds.Contains(p.PerusahaanId) && p.StatusAktif)
                    .OrderBy(p => p.NamaPerusahaan)
                    .ToListAsync();

                // 4.1 Utama
                groupDefinitions.Add((
                    5,
                    mgeCompany.NamaPerusahaan ?? "PT MEGA GLOBAL ENERGY",
                    5,
                    new List<PerusahaanView> { mgeCompany },
                    new List<PerusahaanView>(),
                    mgeCompany.NamaPerusahaan ?? "PT MEGA GLOBAL ENERGY",
                    5,
                    "Utama",
                    "MGE",
                    10
                ));

                // 4.2 Mitra
                groupDefinitions.Add((
                    5,
                    "MITRA KERJA MEGA GLOBAL ENERGY",
                    5,
                    new List<PerusahaanView>(),
                    mgeSubcons,
                    mgeCompany.NamaPerusahaan ?? "PT MEGA GLOBAL ENERGY",
                    5,
                    "Mitra",
                    "MGE",
                    11
                ));

                // 4.3 Total
                groupDefinitions.Add((
                    5,
                    "TOTAL MEGA GLOBAL ENERGY & MITRA",
                    5,
                    new List<PerusahaanView> { mgeCompany },
                    mgeSubcons,
                    mgeCompany.NamaPerusahaan ?? "PT MEGA GLOBAL ENERGY",
                    5,
                    "Total",
                    "MGE",
                    12
                ));
            }

            var startOfMonthMaincon = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonthMaincon = startOfMonthMaincon.AddMonths(1).AddTicks(-1);
            var mainconGroupComparisonList = new List<MainconGroupComparisonViewModel>();
            var allSubconStats = new List<MostActiveSubconViewModel>();
            var processedSubconIds = new HashSet<int>();

            foreach (var grp in groupDefinitions)
            {
                var relatedCompanies = grp.DirectCompanies.Concat(grp.SubconCompanies).Distinct().ToList();
                var companyIds = relatedCompanies.Select(rc => rc.PerusahaanId).ToList();

                // Retrieve compliance data for each company in the group using GetEmployeesComplianceData
                var allGroupEmps = new List<dynamic>();
                var empsByCompany = new Dictionary<int, List<dynamic>>();

                foreach (var rc in relatedCompanies)
                {
                    var compEmps = await GetEmployeesComplianceData(rc.PerusahaanId, null, selectedYear, selectedMonth, grp.ScopeParentId, includeNonTarget: true);
                    empsByCompany[rc.PerusahaanId] = compEmps;
                    allGroupEmps.AddRange(compEmps);
                }

                int totalGroupEmployees = allGroupEmps.Count;
                var groupTargetEmps = allGroupEmps.Where(e => (bool)e.isTargetSap).ToList();
                int employeesWithTargetCount = groupTargetEmps.Count;

                int totalTargetH = groupTargetEmps.Sum(e => (int)e.hazard.target);
                int totalActualH = groupTargetEmps.Sum(e => Math.Min((int)e.hazard.actual, (int)e.hazard.target));

                int totalTargetI = groupTargetEmps.Sum(e => (int)e.inspeksi.target);
                int totalActualI = groupTargetEmps.Sum(e => Math.Min((int)e.inspeksi.actual, (int)e.inspeksi.target));

                int totalTargetS = groupTargetEmps.Sum(e => (int)e.safetyTalk.target);
                int totalActualS = groupTargetEmps.Sum(e => Math.Min((int)e.safetyTalk.actual, (int)e.safetyTalk.target));

                int totalTargetO = groupTargetEmps.Sum(e => (int)e.observasi.target);
                int totalActualO = groupTargetEmps.Sum(e => Math.Min((int)e.observasi.actual, (int)e.observasi.target));

                int totalTargetC = groupTargetEmps.Sum(e => (int)e.coaching.target);
                int totalActualC = groupTargetEmps.Sum(e => Math.Min((int)e.coaching.actual, (int)e.coaching.target));

                int totalGroupTarget = totalTargetH + totalTargetI + totalTargetS + totalTargetO + totalTargetC;
                int totalGroupActual = totalActualH + totalActualI + totalActualS + totalActualO + totalActualC;

                var uncompliantSubs = new List<string>();   // punya target tapi belum ada submisi
                var noTargetSubs = new List<string>();        // tidak ada karyawan ber-target sama sekali

                // Subcon calculations
                foreach (var sub in grp.SubconCompanies)
                {
                    empsByCompany.TryGetValue(sub.PerusahaanId, out var subKaryawans);
                    subKaryawans ??= new List<dynamic>();

                    var subTargetEmps = subKaryawans.Where(e => (bool)e.isTargetSap).ToList();
                    int subEmpsWithTarget = subTargetEmps.Count;

                    int subTargetH = subTargetEmps.Sum(e => (int)e.hazard.target);
                    int subActualH = subTargetEmps.Sum(e => Math.Min((int)e.hazard.actual, (int)e.hazard.target));
                    int subTargetI = subTargetEmps.Sum(e => (int)e.inspeksi.target);
                    int subActualI = subTargetEmps.Sum(e => Math.Min((int)e.inspeksi.actual, (int)e.inspeksi.target));
                    int subTargetS = subTargetEmps.Sum(e => (int)e.safetyTalk.target);
                    int subActualS = subTargetEmps.Sum(e => Math.Min((int)e.safetyTalk.actual, (int)e.safetyTalk.target));
                    int subTargetO = subTargetEmps.Sum(e => (int)e.observasi.target);
                    int subActualO = subTargetEmps.Sum(e => Math.Min((int)e.observasi.actual, (int)e.observasi.target));
                    int subTargetC = subTargetEmps.Sum(e => (int)e.coaching.target);
                    int subActualC = subTargetEmps.Sum(e => Math.Min((int)e.coaching.actual, (int)e.coaching.target));

                    int subTargetTotal = subTargetH + subTargetI + subTargetS + subTargetO + subTargetC;
                    int subActualTotal = subActualH + subActualI + subActualS + subActualO + subActualC;
                    int subRawSubmissions = subKaryawans.Sum(e => (int)e.totalActualAll);

                    if (subEmpsWithTarget == 0)
                    {
                        noTargetSubs.Add(sub.NamaPerusahaan ?? "Unknown");
                    }
                    else
                    {
                        if (subRawSubmissions == 0)
                        {
                            uncompliantSubs.Add(sub.NamaPerusahaan ?? "Unknown");
                        }

                        if (!processedSubconIds.Contains(sub.PerusahaanId))
                        {
                            processedSubconIds.Add(sub.PerusahaanId);
                            allSubconStats.Add(new MostActiveSubconViewModel
                            {
                                PerusahaanId = sub.PerusahaanId,
                                PerusahaanName = sub.NamaPerusahaan ?? "Unknown",
                                ParentCompanyName = grp.SubconParentName,
                                ParentCompanyId = grp.SubconParentId,
                                TotalEmployees = subKaryawans.Count,
                                EmployeesWithTarget = subEmpsWithTarget,
                                ComplianceRate = subTargetTotal > 0 ? Math.Min(100.0, Math.Round((double)subActualTotal / subTargetTotal * 100.0, 1)) : 0,
                                TotalSubmissions = subRawSubmissions,
                                TargetSubmissions = subTargetTotal
                            });
                        }
                    }
                }

                // Helper to check closed status robustly (supports "Closed", "Close", "Selesai", "Complete")
                bool isClosedStatus(string? s)
                {
                    if (string.IsNullOrWhiteSpace(s)) return false;
                    var trimmed = s.Trim();
                    return trimmed.Equals("Closed", StringComparison.OrdinalIgnoreCase)
                        || trimmed.Equals("Close", StringComparison.OrdinalIgnoreCase)
                        || trimmed.Equals("Selesai", StringComparison.OrdinalIgnoreCase)
                        || trimmed.Equals("Complete", StringComparison.OrdinalIgnoreCase);
                }

                // Fetch Action Plans for this group in MTD
                var allGroupActionPlans = await _context.ActionPlans.AsNoTracking()
                    .Where(a => !a.IsDeleted && a.PerusahaanId.HasValue && companyIds.Contains(a.PerusahaanId.Value) && a.Tanggal >= startOfMonthMaincon && a.Tanggal <= endOfMonthMaincon)
                    .Select(a => new { a.PerusahaanId, a.Status, a.RencanaPerbaikan })
                    .ToListAsync();

                int totalGroupAps = allGroupActionPlans.Count;
                int closedGroupAps = allGroupActionPlans.Count(a => isClosedStatus(a.Status));

                var allGroupHazards = await _context.HazardReports.AsNoTracking()
                    .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && companyIds.Contains(h.PerusahaanId.Value) && h.Tanggal >= startOfMonthMaincon && h.Tanggal <= endOfMonthMaincon)
                    .Select(h => new { PerusahaanId = h.PerusahaanId ?? 0, h.StatusTemuan })
                    .ToListAsync();

                int totalGroupHazards = allGroupHazards.Count;
                int closedGroupHazards = allGroupHazards.Count(h => isClosedStatus(h.StatusTemuan));

                // Determine effective findings & closed findings to make sure all findings from PostgreSQL / HazardReports are included
                int effectiveTotalAps = totalGroupAps >= totalGroupHazards && totalGroupAps > 0 ? totalGroupAps : totalGroupHazards;
                int effectiveClosedAps = totalGroupAps >= totalGroupHazards && totalGroupAps > 0 ? closedGroupAps : closedGroupHazards;

                int openGroupAps = Math.Max(0, effectiveTotalAps - effectiveClosedAps);
                double groupClosureRate = effectiveTotalAps > 0 ? Math.Round(Math.Min(100.0, (double)effectiveClosedAps / effectiveTotalAps * 100.0), 1) : 100.0;

                bool isNewPolicyPeriod = (selectedYear > 2026) || (selectedYear == 2026 && selectedMonth >= 9);

                double sapSubmissionRate = totalGroupTarget > 0 ? Math.Round(Math.Min(100.0, (double)totalGroupActual / totalGroupTarget * 100.0), 1) : 0.0;
                double overallComplianceRate = isNewPolicyPeriod 
                    ? Math.Round((0.5 * sapSubmissionRate) + (0.5 * groupClosureRate), 1)
                    : sapSubmissionRate;

                var compVm = new MainconGroupComparisonViewModel
                {
                    MainconId = grp.GroupId,
                    MainconName = grp.GroupName,
                    Category = grp.Category,
                    ParentGroup = grp.ParentGroup,
                    SortOrder = grp.SortOrder,
                    TotalEmployees = totalGroupEmployees,
                    EmployeesWithTargetCount = employeesWithTargetCount,
                    ChildCompanyNames = grp.SubconCompanies.Select(s => s.NamaPerusahaan ?? "Unknown").ToList(),
                    UncompliantChildCompanyNames = uncompliantSubs,
                    NoTargetChildCompanyNames = noTargetSubs,
                    SapSubmissionRate = sapSubmissionRate,
                    ActionPlanClosureRate = groupClosureRate,
                    TotalActionPlans = effectiveTotalAps,
                    ClosedActionPlans = effectiveClosedAps,
                    OpenActionPlans = openGroupAps,
                    OverallComplianceRate = overallComplianceRate,
                    HazardComplianceRate = totalTargetH > 0 ? Math.Round(Math.Min(100.0, (double)totalActualH / totalTargetH * 100.0), 1) : 0,
                    InspeksiComplianceRate = totalTargetI > 0 ? Math.Round(Math.Min(100.0, (double)totalActualI / totalTargetI * 100.0), 1) : 0,
                    SafetyTalkComplianceRate = totalTargetS > 0 ? Math.Round(Math.Min(100.0, (double)totalActualS / totalTargetS * 100.0), 1) : 0,
                    ObservasiComplianceRate = totalTargetO > 0 ? Math.Round(Math.Min(100.0, (double)totalActualO / totalTargetO * 100.0), 1) : 0,
                    CoachingComplianceRate = totalTargetC > 0 ? Math.Round(Math.Min(100.0, (double)totalActualC / totalTargetC * 100.0), 1) : 0,
                    
                    TargetHazard = totalTargetH, ActualHazard = totalActualH,
                    TargetInspeksi = totalTargetI, ActualInspeksi = totalActualI,
                    TargetSafetyTalk = totalTargetS, ActualSafetyTalk = totalActualS,
                    TargetObservasi = totalTargetO, ActualObservasi = totalActualO,
                    TargetCoaching = totalTargetC, ActualCoaching = totalActualC
                };

                mainconGroupComparisonList.Add(compVm);
            }

            bool isCurrentNewPolicy = (selectedYear > 2026) || (selectedYear == 2026 && selectedMonth >= 9);
            ViewBag.IsNewPolicyPeriod = isCurrentNewPolicy;
            ViewBag.MainconGroupComparison = isTopParent
                ? mainconGroupComparisonList
                : mainconGroupComparisonList.Where(m => allowedCompanyIds.Contains(m.MainconId)).ToList();

            // 6. Companies that have never logged in
            var loggedInCompanyIds = await _context.AppUsers
                .Where(u => u.IdPerusahaan.HasValue)
                .Select(u => u.IdPerusahaan!.Value)
                .Distinct()
                .ToListAsync();

            var companiesWithTargets = await _context.KaryawanJabatanMappings
                .Where(m => (m.TargetHazardReport ?? 0) > 0 || 
                            (m.TargetInspeksi ?? 0) > 0 || 
                            (m.TargetSafetyTalk ?? 0) > 0 || 
                            (m.TargetObservasi ?? 0) > 0 || 
                            (m.TargetCoaching ?? 0) > 0)
                .Select(m => m.PerusahaanId)
                .Distinct()
                .ToListAsync();

            var scopedCompanyIds = new HashSet<int> { selectedCompanyId };
            var childIdsScope = await _context.PerusahaanHierarchyRelations.AsNoTracking()
                .Where(r => r.ParentCompanyId == selectedCompanyId && r.ChildIsActive == true && r.ChildCompanyId.HasValue)
                .Select(r => r.ChildCompanyId!.Value)
                .ToListAsync();
            foreach (var id in childIdsScope) scopedCompanyIds.Add(id);
            var directChildIds = await _context.Perusahaans.AsNoTracking()
                .Where(p => p.PerusahaanIndukId == selectedCompanyId && p.StatusAktif)
                .Select(p => p.PerusahaanId)
                .ToListAsync();
            foreach (var id in directChildIds) scopedCompanyIds.Add(id);
            
            // Untuk PT INDEXIM, jangan hitung promoted maincons di scopenya
            if (selectedCompanyId == 1)
            {
                scopedCompanyIds.ExceptWith(promotedMainconIds);
            }

            var scopedCompanies = allCompanies.Where(c => scopedCompanyIds.Contains(c.PerusahaanId) && (isTopParent || allowedCompanyIds.Contains(c.PerusahaanId))).ToList();

            var neverLoggedInCompanies = allCompanies
                .Where(p => !loggedInCompanyIds.Contains(p.PerusahaanId)
                            && companiesWithTargets.Contains(p.PerusahaanId)
                            && (isTopParent || allowedCompanyIds.Contains(p.PerusahaanId)))
                .ToList();

            var relationsForNeverLoggedIn = await _context.PerusahaanHierarchyRelations.AsNoTracking().ToListAsync();

            var neverLoggedInGrouped = neverLoggedInCompanies
                .GroupBy(p => {
                    // Try direct lookup in allCompanies
                    var parent = allCompanies.FirstOrDefault(parentComp => parentComp.PerusahaanId == p.PerusahaanIndukId);
                    if (parent != null && !string.IsNullOrEmpty(parent.NamaPerusahaan))
                    {
                        return parent.NamaPerusahaan;
                    }
                    
                    // Try lookup in hierarchy relations
                    var rel = relationsForNeverLoggedIn.FirstOrDefault(r => r.ChildCompanyId == p.PerusahaanId && !string.IsNullOrEmpty(r.ParentCompanyName));
                    if (rel != null && !string.IsNullOrEmpty(rel.ParentCompanyName))
                    {
                        return rel.ParentCompanyName;
                    }

                    // Fallback to database lookup for PerusahaanIndukId
                    if (p.PerusahaanIndukId.HasValue && p.PerusahaanIndukId.Value > 0)
                    {
                        var dbParent = _context.Perusahaans.FirstOrDefault(dbP => dbP.PerusahaanId == p.PerusahaanIndukId.Value);
                        if (dbParent != null && !string.IsNullOrEmpty(dbParent.NamaPerusahaan))
                        {
                            return dbParent.NamaPerusahaan;
                        }
                    }

                    return "Independent / Maincon";
                })
                .Select(g => new {
                    ParentName = g.Key,
                    Companies = g.OrderBy(c => c.NamaPerusahaan).ToList()
                })
                .OrderBy(g => g.ParentName)
                .ToList<dynamic>();

            ViewBag.NeverLoggedInCompanies = neverLoggedInGrouped;

            // Helper to check closed status robustly
            bool isClosedStatusRank(string? s)
            {
                if (string.IsNullOrWhiteSpace(s)) return false;
                var trimmed = s.Trim();
                return trimmed.Equals("Closed", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("Close", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("Selesai", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("Complete", StringComparison.OrdinalIgnoreCase);
            }

            // 7. Top 10 Best Performance Companies
            // Close rate menjadi beban pembuat SAP (berdasarkan PerusahaanId pembuat Hazard & Action Plan)
            var startOfMonthM = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonthM = startOfMonthM.AddMonths(1).AddTicks(-1);

            var groupInspections = await _context.Inspections.AsNoTracking()
                .Where(i => !i.IsDeleted && i.PerusahaanId.HasValue && i.Tanggal >= startOfMonthM && i.Tanggal <= endOfMonthM)
                .Select(i => new { i.PerusahaanId })
                .ToListAsync();

            var groupSafetyTalks = await _context.SafetyTalks.AsNoTracking()
                .Where(s => !s.IsDeleted && s.Tanggal >= startOfMonthM && s.Tanggal <= endOfMonthM && s.PerusahaanId.HasValue)
                .Select(s => new { s.PerusahaanId })
                .ToListAsync();

            var groupP5ms = await _context.P5ms.AsNoTracking()
                .Where(p => !p.IsDeleted && p.Tanggal >= startOfMonthM && p.Tanggal <= endOfMonthM && p.PerusahaanId.HasValue)
                .Select(p => new { p.PerusahaanId })
                .ToListAsync();

            var groupCoachingCreators = await _context.Coachings.AsNoTracking()
                .Where(co => !co.IsDeleted && co.CreatedAt >= startOfMonthM && co.CreatedAt <= endOfMonthM && co.PerusahaanId.HasValue)
                .Select(co => new { co.PerusahaanId })
                .ToListAsync();

            var groupCoachingParticipants = await (from p in _context.CoachingParticipants.AsNoTracking()
                                                   join k in _context.Karyawans.AsNoTracking() on p.Nik equals k.NoNik
                                                   where p.Coaching != null && !p.Coaching.IsDeleted && p.Coaching.CreatedAt >= startOfMonthM && p.Coaching.CreatedAt <= endOfMonthM && k.IdPerusahaan > 0
                                                   select new { PerusahaanId = (int?)k.IdPerusahaan })
                                                   .ToListAsync();

            var groupCoachings = groupCoachingCreators.Concat(groupCoachingParticipants).ToList();

            var groupObservations = await (from o in _context.Observations.AsNoTracking()
                                           join k in _context.Karyawans.AsNoTracking() on o.Nik equals k.NoNik
                                           where !o.IsDeleted && o.CreatedAt >= startOfMonthM && o.CreatedAt <= endOfMonthM && k.IdPerusahaan > 0
                                           select new { PerusahaanId = (int?)k.IdPerusahaan })
                                           .ToListAsync();

            var allHazardsMonth = (await _context.HazardReports
                .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && h.Tanggal >= startOfMonthM && h.Tanggal <= endOfMonthM && h.Nik != null)
                .Select(h => new { h.PerusahaanId, Nik = h.Nik.Trim(), h.Tanggal, h.Waktu, h.Lokasi, h.StatusTemuan, Temuan = h.Temuan.Substring(0, 100) })
                .Distinct()
                .ToListAsync())
                .Select(h => new { h.PerusahaanId, h.Nik, h.StatusTemuan })
                .ToList();

            var hazardCounts = allHazardsMonth.GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var closedHazardCounts = allHazardsMonth.Where(h => isClosedStatusRank(h.StatusTemuan)).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var inspCounts = groupInspections.Where(h => h.PerusahaanId.HasValue).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var stCounts = groupSafetyTalks.Where(h => h.PerusahaanId.HasValue).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var obsCounts = groupObservations.Where(h => h.PerusahaanId.HasValue).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var p5mCounts = groupP5ms.Where(h => h.PerusahaanId.HasValue).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var coaCounts = groupCoachings.Where(h => h.PerusahaanId.HasValue).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());

            var actionPlansMonth = await _context.ActionPlans
                .Where(a => !a.IsDeleted && a.PerusahaanId != null && (
                    (a.Tanggal >= startOfMonthM && a.Tanggal <= endOfMonthM) ||
                    (a.CreatedAt >= startOfMonthM && a.CreatedAt <= endOfMonthM)
                ))
                .Select(a => new { a.PerusahaanId, a.Status, a.Tanggal, a.TanggalPerbaikan })
                .ToListAsync();
            
            var apGroups = actionPlansMonth.GroupBy(a => a.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.ToList());

            // Scaled targets by company
            var allActiveKaryawans = await _context.Karyawans.AsNoTracking()
                .Where(k => k.StatusAktif == true && (k.TanggalMasuk == null || k.TanggalMasuk <= endOfMonthM))
                .ToListAsync();

            var allActiveKaryawanIds = allActiveKaryawans.Select(k => k.IdKaryawan).ToList();
            var allActiveTargets = await _context.KaryawanJabatanMappings.AsNoTracking()
                .Where(m => allActiveKaryawanIds.Contains(m.KaryawanId))
                .ToListAsync();
            var allActiveTargetsDict = allActiveTargets.ToDictionary(m => m.KaryawanId);

            var allActiveNiks = allActiveKaryawans.Select(k => k.NoNik).Where(nik => !string.IsNullOrEmpty(nik)).ToList();
            var allActiveRosters = await _context.Rosters.AsNoTracking()
                .Where(r => allActiveNiks.Contains(r.Nik))
                .ToListAsync();
            var allActiveRostersByNik = allActiveRosters
                .GroupBy(r => r.Nik, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var indeximRosterSummaries = await _indeximRosterService.GetIndeximRosterSummariesAsync(selectedYear, selectedMonth);

            var targetDict = new Dictionary<int, int>();
            int totalDaysInMonthTargetDict = DateTime.DaysInMonth(selectedYear, selectedMonth);

            int ScaleTargetTargetDict(int baseTarget, double rat, int daysOnsite)
            {
                if (baseTarget == 0) return 0;
                if (daysOnsite == 0) return 0;
                int scaled = (int)Math.Round(baseTarget * rat, MidpointRounding.AwayFromZero);
                return Math.Max(scaled, 1);
            }

            foreach (var emp in allActiveKaryawans)
            {
                int hTar = 0, insTar = 0, stTar = 0, obsTar = 0, cTar = 0;
                if (allActiveTargetsDict.TryGetValue(emp.IdKaryawan, out var t))
                {
                    hTar = t.TargetHazardReport ?? 2;
                    insTar = t.TargetInspeksi ?? 1;
                    stTar = t.TargetSafetyTalk ?? 1;
                    obsTar = t.TargetObservasi ?? 0;
                    cTar = t.TargetCoaching ?? 0;
                }

                if (hTar + insTar + stTar + obsTar + cTar == 0)
                {
                    continue;
                }

                var nik = (emp.NoNik ?? string.Empty).Trim();

                var relevantRosters = (!string.IsNullOrEmpty(nik) && allActiveRostersByNik.TryGetValue(nik, out var empRosters) && empRosters != null)
                    ? empRosters.Where(r => r.AwalDinas.Date <= endOfMonthM.Date && (r.AkhirCuti.Date >= startOfMonthM.Date || r.AkhirDinas.Date >= startOfMonthM.Date)).ToList()
                    : null;

                DateTime effectiveEmpStart = (emp.TanggalMasuk.HasValue && emp.TanggalMasuk.Value > startOfMonthM)
                    ? emp.TanggalMasuk.Value
                    : startOfMonthM;

                var (onsiteDays, hasRoster, _) = ComputeEmployeeOnsiteDays(
                    emp.IdPerusahaan,
                    nik,
                    effectiveEmpStart,
                    startOfMonthM,
                    endOfMonthM,
                    totalDaysInMonthTargetDict,
                    relevantRosters,
                    indeximRosterSummaries);

                double ratio = hasRoster ? (double)onsiteDays / totalDaysInMonthTargetDict : 1.0;

                int mtdTgtH = hasRoster ? ScaleTargetTargetDict(hTar, ratio, onsiteDays) : hTar;
                int mtdTgtI = hasRoster ? ScaleTargetTargetDict(insTar, ratio, onsiteDays) : insTar;
                int mtdTgtST = hasRoster ? ScaleTargetTargetDict(stTar, ratio, onsiteDays) : stTar;
                int mtdTgtO = hasRoster ? ScaleTargetTargetDict(obsTar, ratio, onsiteDays) : obsTar;
                int mtdTgtC = hasRoster ? ScaleTargetTargetDict(cTar, ratio, onsiteDays) : cTar;

                int empTotalTarget = mtdTgtH + mtdTgtI + mtdTgtST + mtdTgtO + mtdTgtC;
                if (empTotalTarget > 0)
                {
                    if (targetDict.ContainsKey(emp.IdPerusahaan))
                    {
                        targetDict[emp.IdPerusahaan] += empTotalTarget;
                    }
                    else
                    {
                        targetDict[emp.IdPerusahaan] = empTotalTarget;
                    }
                }
            }

            var compQualitySummary = await _qualityService.GetMonthlyQualityStatsAsync(selectedYear, selectedMonth);
            var performanceList = new List<CompanyPerformanceViewModel>();
            int maxKuantitas = 1;
            int maxTargetAll = 1;
            foreach (var kv in targetDict) { if (kv.Value > maxTargetAll) maxTargetAll = kv.Value; }

            foreach (var comp in allCompanies)
            {
                int cId = comp.PerusahaanId;
                int hC = hazardCounts.TryGetValue(cId, out int v1) ? v1 : 0;
                int hCClosed = closedHazardCounts.TryGetValue(cId, out int v7) ? v7 : 0;
                int iC = inspCounts.TryGetValue(cId, out int v2) ? v2 : 0;
                int sC = stCounts.TryGetValue(cId, out int v3) ? v3 : 0;
                int oC = obsCounts.TryGetValue(cId, out int v4) ? v4 : 0;
                int pC = p5mCounts.TryGetValue(cId, out int v5) ? v5 : 0;
                int coaC = coaCounts.TryGetValue(cId, out int v6) ? v6 : 0;
                
                int totalTemuan = hC + iC + sC + oC + pC + coaC;
                int totalTarget = targetDict.TryGetValue(cId, out int tgt) ? tgt : 0;
                
                if (totalTemuan > maxKuantitas) maxKuantitas = totalTemuan;

                int totalAp = 0;
                int closedAp = 0;
                double sumDays = 0;
                int apWithDays = 0;

                if (apGroups.TryGetValue(cId, out var apList))
                {
                    totalAp = apList.Count;
                    foreach (var ap in apList)
                    {
                        if (isClosedStatusRank(ap.Status))
                        {
                            closedAp++;
                            if (ap.TanggalPerbaikan.HasValue)
                            {
                                var diff = (ap.TanggalPerbaikan.Value - ap.Tanggal).TotalDays;
                                sumDays += Math.Max(0, diff);
                                apWithDays++;
                            }
                        }
                    }
                }

                // Close rate adalah beban pembuat SAP (berdasarkan Hazard & Action Plan yang dibuat perusahaan cId)
                int effectiveTotalAp = totalAp >= hC && totalAp > 0 ? totalAp : hC;
                int effectiveClosedAp = totalAp >= hC && totalAp > 0 ? closedAp : hCClosed;

                double closeRate = effectiveTotalAp > 0 ? ((double)effectiveClosedAp / effectiveTotalAp * 100.0) : 100.0;
                double avgSpeed = apWithDays > 0 ? sumDays / apWithDays : (effectiveClosedAp > 0 ? 1 : 14); // default speed

                if (totalTemuan > 0)
                {
                    performanceList.Add(new CompanyPerformanceViewModel
                    {
                        PerusahaanId = cId,
                        CompanyName = comp.NamaPerusahaan ?? "Unknown",
                        TotalTemuan = totalTemuan,
                        TotalTarget = totalTarget,
                        TotalHazard = hC,
                        TotalClosedHazard = hCClosed,
                        TotalActionPlan = effectiveTotalAp,
                        TotalClosedActionPlan = effectiveClosedAp,
                        CloseRate = closeRate,
                        AvgSpeedDays = avgSpeed,
                        AvgQuality = (compQualitySummary.CompStats.TryGetValue(cId, out var cQComp) && cQComp.TotalRated > 0)
                            ? Math.Round((cQComp.ScoreKualitas / 100.0) * 5.0, 2)
                            : 5.0
                    });
                }
            }

            foreach (var p in performanceList)
            {
                p.MaxTargetAll = maxTargetAll;
                p.ScorePencapaian = p.TotalTarget > 0 ? Math.Min(100.0, ((double)p.TotalTemuan / p.TotalTarget) * 100.0) : (p.TotalTemuan > 0 ? 100.0 : 0.0);
                p.ScoreSkalaBeban = maxTargetAll > 0 ? (Math.Log10(p.TotalTarget + 1) / Math.Log10(maxTargetAll + 1)) * 100.0 : 0.0;
                p.ScoreCloseRate = p.CloseRate;
                p.ScoreKualitas = (p.AvgQuality / 5.0) * 100.0;
                
                // Speed Score (Kecepatan dihapus dari bobot penilaian skor total)
                p.ScoreKecepatan = Math.Max(0.0, 100.0 - (p.AvgSpeedDays / 14.0 * 100.0));

                if (isCurrentNewPolicy)
                {
                    // Kebijakan Baru (Mulai September 2026): Capaian 35% + Close Rate 30% + Kualitas SAP 25% + Skala Beban 10% (Kecepatan 0%)
                    p.TotalScore = (p.ScorePencapaian * 0.35) + (p.ScoreCloseRate * 0.30) + (p.ScoreKualitas * 0.25) + (p.ScoreSkalaBeban * 0.10);
                }
                else
                {
                    // Kebijakan Historis (Sebelum September 2026): Multi-faktor 40-25-20-15 (Kecepatan 0%, Kualitas 25%)
                    p.TotalScore = (p.ScoreCloseRate * 0.40) + (p.ScoreKualitas * 0.25) + (p.ScorePencapaian * 0.20) + (p.ScoreSkalaBeban * 0.15);
                }
            }

            ViewBag.MaxTargetAll = maxTargetAll;
            var topPerfList = performanceList.OrderByDescending(p => p.TotalScore).Take(10).ToList();
            ViewBag.TopPerformanceList = topPerfList;

            var indeximSubconIdSet = new HashSet<int>(indeximSubconIds);
            var topIndeximMitraPerfList = performanceList
                .Where(p => indeximSubconIdSet.Contains(p.PerusahaanId))
                .OrderByDescending(p => p.TotalScore)
                .ToList();
            ViewBag.TopIndeximMitraPerformanceList = topIndeximMitraPerfList;

            var selectedComp = allowedCompanies.FirstOrDefault(c => c.PerusahaanId == selectedCompanyId);
            var aiComplianceAnalysis = Services.SapComplianceAiEngine.AnalyzeCompliance(
                selectedYear,
                selectedMonth,
                selectedCompanyId,
                selectedComp?.NamaPerusahaan,
                departmentName,
                mainconGroupComparisonList,
                topPerfList,
                neverLoggedInGrouped
            );
            ViewBag.AiComplianceAnalysis = aiComplianceAnalysis;

            return View(new List<ComplianceEmployeeViewModel>());
        }

        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> GetGeoSafetyRadar(string? area = null, int? year = null, int? month = null)
        {
            var (mapCompanyId, mapAllowedCompanyIds) = await ResolveMapCompanyScopeAsync();
            var geoSafetyData = await BuildGeoSafetyRadarDataAsync(mapCompanyId, mapAllowedCompanyIds, area?.Trim(), true, year, month);

            return Json(new
            {
                hazardPoints = geoSafetyData.HazardPoints,
                inspectionPoints = geoSafetyData.InspectionPoints,
                p5mPoints = geoSafetyData.P5mPoints,
                safetyTalkPoints = geoSafetyData.SafetyTalkPoints,
                geoAreaOptions = geoSafetyData.GeoAreaOptions,
                selectedGeoArea = geoSafetyData.SelectedGeoArea
            });
        }

        private static bool TryParseCoordinates(string? lokasi, out double lat, out double lon)
        {
            lat = 0;
            lon = 0;
            if (string.IsNullOrWhiteSpace(lokasi)) return false;

            var match = System.Text.RegularExpressions.Regex.Match(lokasi, @"(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)");
            if (!match.Success) return false;

            return double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out lat) &&
                   double.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out lon);
        }

        private static string? NormalizeImagePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var normalized = path.Trim();
            if (normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return "/ImageProxy/Get?url=" + Uri.EscapeDataString(normalized);
            }
            if (normalized.StartsWith("/", StringComparison.Ordinal))
            {
                return normalized;
            }

            return "/" + normalized.TrimStart('/');
        }

        private static string? ExtractFirstInspectionImageUrl(string? lampiranJson)
        {
            if (string.IsNullOrWhiteSpace(lampiranJson)) return null;
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(lampiranJson);
                if (dict == null || dict.Count == 0) return null;

                foreach (var value in dict.Values)
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return NormalizeImagePath(value);
                    }
                }
            }
            catch
            {
                return null;
            }

            return null;
        }

        [HttpGet]
        public async Task<IActionResult> DownloadUncompliantReport(string range = "week")
        {
            var jobTitle = User.FindFirst("JobTitle")?.Value;
            var isAdmin = User.IsInRole("Admin");
            var department = User.FindFirst("Department")?.Value;
            bool isSafetyRole = CheckIsSafetyRole(jobTitle, department, isAdmin);

            if (!isSafetyRole)
            {
                return Forbid();
            }

            var compIdStr = User.FindFirst("CompanyId")?.Value;
            int? companyId = int.TryParse(compIdStr, out int cid) && cid > 0 ? cid : (int?)null;

            if (isAdmin || isSafetyRole)
            {
                companyId = null;
            }

            // Date ranges
            var now = DateTime.Now;
            var startOfWeek = DateTime.Today.AddDays(-6); // rolling 7 calendar days (today inclusive)
            var startOfMonth = new DateTime(now.Year, now.Month, 1);
            var targetStart = range == "month" ? startOfMonth : startOfWeek;

            // Query active employees
            var allKaryawansQuery = from k in _context.Karyawans
                                    join p in _context.Personals on k.IdPersonal equals p.IdPersonal
                                    join d in _context.Departemens on k.IdDepartemen equals d.DepartemenId into dg
                                    from d in dg.DefaultIfEmpty()
                                    join c in _context.Perusahaans on k.IdPerusahaan equals c.PerusahaanId into cg
                                    from c in cg.DefaultIfEmpty()
                                    where k.StatusAktif == true && (companyId == null || k.IdPerusahaan == companyId.Value)
                                    select new
                                    {
                                        k.NoNik,
                                        p.NamaLengkap,
                                        NamaDepartemen = d != null ? d.NamaDepartemen : "General",
                                        NamaPerusahaan = c != null ? c.NamaPerusahaan : "Unknown"
                                    };
            var activeKaryawans = await allKaryawansQuery.ToListAsync();

            // Submissions query
            var hazards = _context.HazardReports.Where(h => !h.IsDeleted && (companyId == null || h.PerusahaanId == companyId) && h.Tanggal >= targetStart);
            var inspections = _context.Inspections.Where(i => !i.IsDeleted && (companyId == null || i.PerusahaanId == companyId) && i.Tanggal >= targetStart);
            var safetyTalks = _context.SafetyTalks.Where(s => !s.IsDeleted && (companyId == null || s.PerusahaanId == companyId) && s.Tanggal >= targetStart);
            var p5ms = _context.P5ms.Where(p => !p.IsDeleted && (companyId == null || p.PerusahaanId == companyId) && p.Tanggal >= targetStart);
            var coachings = _context.Coachings.Where(c => !c.IsDeleted && (companyId == null || c.PerusahaanId == companyId) && c.CreatedAt >= targetStart);

            // Average closure days for this company
            var closedActions = await _context.ActionPlans
                .Where(a => !a.IsDeleted && a.Status == "Closed" && a.TanggalPerbaikan != null && (companyId == null || a.PerusahaanId == companyId.Value))
                .Select(a => new { a.CreatedAt, a.TanggalPerbaikan })
                .ToListAsync();

            double avgClosureDays = 0;
            if (closedActions.Count > 0)
            {
                var totalDays = closedActions.Sum(a => ((a.TanggalPerbaikan ?? a.CreatedAt) - a.CreatedAt).TotalDays);
                avgClosureDays = Math.Round(totalDays / closedActions.Count, 1);
            }

            var allKaryawansList = await _context.Karyawans.Where(k => k.StatusAktif).ToListAsync();
            var targetMappings = await _context.KaryawanJabatanMappings.ToListAsync();
            var mappingsDict = new Dictionary<int, KaryawanJabatanMappingPreviewView>();
            foreach (var m in targetMappings)
            {
                mappingsDict[m.KaryawanId] = m;
            }

            var employeeTargetsByNik = new Dictionary<string, (int hazard, int total)>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in allKaryawansList)
            {
                int hTar = 2;
                int insTar = 1;
                int stTar = 1;
                int obsTar = 0;
                int cTar = 0;

                if (mappingsDict.TryGetValue(k.IdKaryawan, out var m))
                {
                    hTar = m.TargetHazardReport ?? 2;
                    insTar = m.TargetInspeksi ?? 1;
                    stTar = m.TargetSafetyTalk ?? 1;
                    obsTar = m.TargetObservasi ?? 0;
                    cTar = m.TargetCoaching ?? 0;
                }

                int totalTar = hTar + insTar + stTar + obsTar + cTar;
                var cleanNik = (k.NoNik ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(cleanNik))
                {
                    employeeTargetsByNik[cleanNik] = (hTar, totalTar);
                }
            }

            var submitters = new Dictionary<string, int>();
            var hazNiks = await hazards.Where(h => h.Nik != null).Select(h => new { Nik = h.Nik.Trim(), h.Tanggal, h.Waktu, Temuan = h.Temuan.Substring(0, 100) }).Distinct().Select(h => h.Nik).ToListAsync();
            var insNiks = await inspections.Where(i => i.Nik != null).Select(i => new { Nik = i.Nik.Trim(), i.Tanggal, i.Waktu }).Distinct().Select(i => i.Nik).ToListAsync();
            var rawSafNiks = await safetyTalks.Where(s => s.Nik != null).Select(s => new { Nik = s.Nik.Trim(), s.Tanggal }).ToListAsync();
            var safNiks = rawSafNiks.Select(s => s.Nik).ToList();
            var p5mNiks = await p5ms.Where(p => p.Nik != null).Select(p => new { Nik = p.Nik.Trim(), p.Tanggal, p.Waktu }).Distinct().Select(p => p.Nik).ToListAsync();

            foreach (var nik in hazNiks.Concat(insNiks).Concat(safNiks).Concat(p5mNiks))
            {
                if (string.IsNullOrEmpty(nik)) continue;
                var cleanNik = nik.Trim();
                submitters[cleanNik] = submitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
            }

            var coachList = await coachings.Where(c => c.Nik != null).Select(c => new { c.Id, Nik = c.Nik.Trim(), c.Tanggal, c.Waktu }).Distinct().ToListAsync();
            foreach (var item in coachList)
            {
                if (!string.IsNullOrEmpty(item.Nik))
                {
                    var cleanNik = item.Nik.Trim();
                    submitters[cleanNik] = submitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
                }
                var pts = await _context.CoachingParticipants.Where(p => p.CoachingId == item.Id && p.Nik != null).Select(p => p.Nik.Trim()).Distinct().ToListAsync();
                foreach (var pNik in pts)
                {
                    if (!string.IsNullOrEmpty(pNik))
                    {
                        var cleanNik = pNik.Trim();
                        submitters[cleanNik] = submitters.TryGetValue(cleanNik, out var count) ? count + 1 : 1;
                    }
                }
            }

            var uncompliantList = new List<UncompliantEmployeeViewModel>();
            foreach (var k in activeKaryawans)
            {
                var cleanNik = k.NoNik.Trim();
                int count = submitters.ContainsKey(cleanNik) ? submitters[cleanNik] : 0;

                int empTotalMonthlyTarget = 4;
                if (employeeTargetsByNik.TryGetValue(cleanNik, out var et))
                {
                    empTotalMonthlyTarget = et.total;
                }

                if (empTotalMonthlyTarget > 0)
                {
                    if (range == "week")
                    {
                        int empWeeklyTarget = (int)Math.Round(empTotalMonthlyTarget / 4.0, MidpointRounding.AwayFromZero);
                        if (empWeeklyTarget < 1) empWeeklyTarget = 1;

                        if (count < empWeeklyTarget)
                        {
                            uncompliantList.Add(new UncompliantEmployeeViewModel
                            {
                                Nik = k.NoNik,
                                Nama = k.NamaLengkap,
                                Departemen = k.NamaDepartemen,
                                Perusahaan = k.NamaPerusahaan,
                                SubmissionCount = count
                            });
                        }
                    }
                    else if (range == "month")
                    {
                        if (count < empTotalMonthlyTarget)
                        {
                            uncompliantList.Add(new UncompliantEmployeeViewModel
                            {
                                Nik = k.NoNik,
                                Nama = k.NamaLengkap,
                                Departemen = k.NamaDepartemen,
                                Perusahaan = k.NamaPerusahaan,
                                SubmissionCount = count
                            });
                        }
                    }
                }
            }

            // Retrieve full submission history details
            var allHazards = await hazards.OrderByDescending(h => h.CreatedAt).Select(h => new PerformanceHistoryViewModel
            {
                Type = "Hazard",
                Title = h.Lokasi ?? h.Area ?? "Umum",
                Description = h.Temuan ?? "",
                Date = h.CreatedAt,
                Nik = h.Nik,
                User = h.Nama
            }).ToListAsync();

            var allInspections = await inspections.OrderByDescending(i => i.CreatedAt).Select(i => new PerformanceHistoryViewModel
            {
                Type = "Inspection",
                Title = i.JenisInspeksi ?? "Umum",
                Description = "Area " + (i.Area ?? "umum"),
                Date = i.CreatedAt,
                Nik = i.Nik,
                User = i.Nama
            }).ToListAsync();

            var allSafetyTalks = await safetyTalks.OrderByDescending(s => s.CreatedAt).Select(s => new PerformanceHistoryViewModel
            {
                Type = "SafetyTalk",
                Title = s.Judul ?? "Talk",
                Description = s.Keterangan ?? "",
                Date = s.CreatedAt,
                Nik = s.Nik,
                User = s.Nama
            }).ToListAsync();

            var allP5ms = await p5ms.OrderByDescending(p => p.CreatedAt).Select(p => new PerformanceHistoryViewModel
            {
                Type = "P5m",
                Title = p.Judul ?? "Pre-Start",
                Description = p.Keterangan ?? "",
                Date = p.CreatedAt,
                Nik = p.Nik,
                User = p.Nama
            }).ToListAsync();

            var fullHistory = allHazards.Concat(allInspections).Concat(allSafetyTalks).Concat(allP5ms)
                .OrderByDescending(x => x.Date)
                .ToList();

            // Generate ClosedXML Excel with Multi-Sheet
            using (var workbook = new XLWorkbook())
            {
                // ==================== SHEET 1: RINGKASAN ====================
                var wsSummary = workbook.Worksheets.Add("Ringkasan Performa");
                
                wsSummary.Cell(1, 1).Value = "LAPORAN RINGKASAN PERFORMA SAP";
                wsSummary.Cell(1, 1).Style.Font.Bold = true;
                wsSummary.Cell(1, 1).Style.Font.FontSize = 14;
                
                wsSummary.Cell(2, 1).Value = $"Periode: {(range == "week" ? "Minggu Ini" : "Bulan Ini")}";
                wsSummary.Cell(2, 1).Style.Font.Italic = true;
                
                wsSummary.Cell(3, 1).Value = $"Tanggal Export: {DateTime.Now.ToString("dd MMM yyyy HH:mm")}";
                wsSummary.Cell(3, 1).Style.Font.Italic = true;

                // Summary KPI Table
                wsSummary.Cell(5, 1).Value = "METRIK KINERJA SAFETY (KPI)";
                wsSummary.Cell(5, 2).Value = "NILAI";
                var sumHeaderRange = wsSummary.Range(5, 1, 5, 2);
                sumHeaderRange.Style.Font.Bold = true;
                sumHeaderRange.Style.Fill.BackgroundColor = XLColor.AirForceBlue;
                sumHeaderRange.Style.Font.FontColor = XLColor.White;

                wsSummary.Cell(6, 1).Value = "Total Karyawan Aktif";
                wsSummary.Cell(6, 2).Value = activeKaryawans.Count;

                wsSummary.Cell(7, 1).Value = "Total Laporan SAP Masuk";
                wsSummary.Cell(7, 2).Value = hazNiks.Count + insNiks.Count + safNiks.Count + p5mNiks.Count + coachList.Count;

                wsSummary.Cell(8, 1).Value = "Rata-rata Durasi Perbaikan Hazard (Hari)";
                wsSummary.Cell(8, 2).Value = avgClosureDays;

                wsSummary.Cell(9, 1).Value = "Kepatuhan Target SAP Perusahaan (%)";
                double totalReal = hazNiks.Count + insNiks.Count + safNiks.Count + p5mNiks.Count + coachList.Count;
                double totalTar = 0;
                foreach (var k in activeKaryawans)
                {
                    var cleanNik = k.NoNik.Trim();
                    int empTotalMonthlyTarget = 4;
                    if (employeeTargetsByNik.TryGetValue(cleanNik, out var et))
                    {
                        empTotalMonthlyTarget = et.total;
                    }

                    if (range == "month")
                    {
                        totalTar += empTotalMonthlyTarget;
                    }
                    else
                    {
                        int empWeeklyTarget = (int)Math.Round(empTotalMonthlyTarget / 4.0, MidpointRounding.AwayFromZero);
                        if (empWeeklyTarget < 1 && empTotalMonthlyTarget > 0) empWeeklyTarget = 1;
                        totalTar += empWeeklyTarget;
                    }
                }

                wsSummary.Cell(9, 2).Value = totalTar > 0 ? $"{Math.Round(totalReal / totalTar * 100.0, 1)}%" : "0%";

                var tableBorderRange = wsSummary.Range(5, 1, 9, 2);
                tableBorderRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                tableBorderRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;

                wsSummary.Columns().AdjustToContents();

                // ==================== SHEET 2: KEPATUHAN KARYAWAN ====================
                var worksheet = workbook.Worksheets.Add("Belum Buat SAP");
                
                worksheet.Cell(1, 1).Value = "LAPORAN KARYAWAN BELUM MEMENUHI KEPATUHAN SAP";
                worksheet.Cell(1, 1).Style.Font.Bold = true;
                worksheet.Cell(1, 1).Style.Font.FontSize = 14;
                
                worksheet.Cell(2, 1).Value = $"Periode: {(range == "week" ? "Minggu Ini (Target Dinamis Per Karyawan)" : "Bulan Ini (Target Dinamis Per Karyawan)")}";
                worksheet.Cell(2, 1).Style.Font.Italic = true;

                worksheet.Cell(4, 1).Value = "No NIK";
                worksheet.Cell(4, 2).Value = "Nama Lengkap";
                worksheet.Cell(4, 3).Value = "Departemen";
                worksheet.Cell(4, 4).Value = "Perusahaan";
                worksheet.Cell(4, 5).Value = "Jumlah Laporan Masuk";
                worksheet.Cell(4, 6).Value = "Status Target";

                var headerRange = worksheet.Range(4, 1, 4, 6);
                headerRange.Style.Font.Bold = true;
                headerRange.Style.Fill.BackgroundColor = XLColor.AirForceBlue;
                headerRange.Style.Font.FontColor = XLColor.White;

                int row = 5;
                foreach (var emp in uncompliantList)
                {
                    worksheet.Cell(row, 1).Value = emp.Nik;
                    worksheet.Cell(row, 2).Value = emp.Nama;
                    worksheet.Cell(row, 3).Value = emp.Departemen;
                    worksheet.Cell(row, 4).Value = emp.Perusahaan;
                    worksheet.Cell(row, 5).Value = emp.SubmissionCount;

                    int empTotalMonthlyTarget = 4;
                    if (employeeTargetsByNik.TryGetValue(emp.Nik.Trim(), out var et))
                    {
                        empTotalMonthlyTarget = et.total;
                    }
                    int empWeeklyTarget = (int)Math.Round(empTotalMonthlyTarget / 4.0, MidpointRounding.AwayFromZero);
                    if (empWeeklyTarget < 1 && empTotalMonthlyTarget > 0) empWeeklyTarget = 1;

                    worksheet.Cell(row, 6).Value = range == "week" ? $"Kurang Laporan ({emp.SubmissionCount}/{empWeeklyTarget})" : $"Kurang Laporan ({emp.SubmissionCount}/{empTotalMonthlyTarget})";

                    row++;
                }

                worksheet.Columns().AdjustToContents();

                // ==================== SHEET 3: RIWAYAT AKTIVITAS ====================
                var wsHistory = workbook.Worksheets.Add("Riwayat Aktivitas SAP");
                
                wsHistory.Cell(1, 1).Value = "DAFTAR INPUTAN AKTIVITAS SAP KARYAWAN";
                wsHistory.Cell(1, 1).Style.Font.Bold = true;
                wsHistory.Cell(1, 1).Style.Font.FontSize = 14;
                
                wsHistory.Cell(2, 1).Value = $"Periode: {(range == "week" ? "Minggu Ini" : "Bulan Ini")}";
                wsHistory.Cell(2, 1).Style.Font.Italic = true;

                wsHistory.Cell(4, 1).Value = "Tanggal & Waktu";
                wsHistory.Cell(4, 2).Value = "NIK Pengirim";
                wsHistory.Cell(4, 3).Value = "Nama Pengirim";
                wsHistory.Cell(4, 4).Value = "Modul SAP";
                wsHistory.Cell(4, 5).Value = "Lokasi/Judul";
                wsHistory.Cell(4, 6).Value = "Deskripsi Temuan/Keterangan";

                var histHeaderRange = wsHistory.Range(4, 1, 4, 6);
                histHeaderRange.Style.Font.Bold = true;
                histHeaderRange.Style.Fill.BackgroundColor = XLColor.AirForceBlue;
                histHeaderRange.Style.Font.FontColor = XLColor.White;

                int hRow = 5;
                foreach (var hist in fullHistory)
                {
                    wsHistory.Cell(hRow, 1).Value = hist.Date.ToString("yyyy-MM-dd HH:mm");
                    wsHistory.Cell(hRow, 2).Value = hist.Nik;
                    wsHistory.Cell(hRow, 3).Value = hist.User;
                    wsHistory.Cell(hRow, 4).Value = hist.Type;
                    wsHistory.Cell(hRow, 5).Value = hist.Title;
                    wsHistory.Cell(hRow, 6).Value = hist.Description;

                    hRow++;
                }

                wsHistory.Columns().AdjustToContents();

                using (var stream = new MemoryStream())
                {
                    workbook.SaveAs(stream);
                    var content = stream.ToArray();
                    string fileName = $"Laporan_SAP_Safety_{range}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";
                    return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
                }
            }
        }

        [HttpGet]
        [Route("/Performance/ExportHazardSummaryExcel")]
        public async Task<IActionResult> ExportHazardSummaryExcel()
        {
            string primaryPath = @"D:\Summary_TTA_KTA_3Bulan.xlsx";
            string fallbackPath = Path.Combine(Directory.GetCurrentDirectory(), "Summary_TTA_KTA_3Bulan.xlsx");

            if (System.IO.File.Exists(primaryPath))
            {
                var bytes = await System.IO.File.ReadAllBytesAsync(primaryPath);
                return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Summary_TTA_KTA_3Bulan.xlsx");
            }
            else if (System.IO.File.Exists(fallbackPath))
            {
                var bytes = await System.IO.File.ReadAllBytesAsync(fallbackPath);
                return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Summary_TTA_KTA_3Bulan.xlsx");
            }

            return NotFound("File Summary TTA & KTA belum tersedia.");
        }

        private bool CheckIsSafetyRole(string? jobTitle, string? department, bool isAdmin)
        {
            if (isAdmin) return true;
            if (string.IsNullOrEmpty(jobTitle) && string.IsNullOrEmpty(department)) return false;

            var subKeywords = new[] { "safety", "hse", "ohs", "k3" };
            
            if (!string.IsNullOrEmpty(jobTitle))
            {
                foreach (var kw in subKeywords)
                {
                    if (jobTitle.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                if (System.Text.RegularExpressions.Regex.IsMatch(jobTitle, @"\b(she)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(department))
            {
                foreach (var kw in subKeywords)
                {
                    if (department.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                if (System.Text.RegularExpressions.Regex.IsMatch(department, @"\b(she)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private List<KaryawanView> FilterEmployeesByParentScope(List<KaryawanView> employees, int parentId, List<PerusahaanView> allCompanies, List<PerusahaanHierarchyRelationView> relations)
        {
            var companyParentsMap = new Dictionary<int, HashSet<int>>();
            foreach (var c in allCompanies)
            {
                var parents = new HashSet<int>();
                if (c.PerusahaanIndukId.HasValue && c.PerusahaanIndukId.Value > 0)
                {
                    parents.Add(c.PerusahaanIndukId.Value);
                }
                var relParents = relations
                    .Where(r => r.ChildCompanyId == c.PerusahaanId && r.ParentCompanyId.HasValue && r.ParentIsActive == true)
                    .Select(r => r.ParentCompanyId!.Value);
                foreach (var pId in relParents)
                {
                    parents.Add(pId);
                }
                companyParentsMap[c.PerusahaanId] = parents;
            }

            return employees.Where(emp => {
                if (emp.IdPerusahaan == parentId)
                {
                    return true;
                }
                
                if (companyParentsMap.TryGetValue(emp.IdPerusahaan, out var parents))
                {
                    if (parents.Count > 1)
                    {
                        var relasiIds = relations
                            .Where(r => r.ChildCompanyId == emp.IdPerusahaan && (r.ParentCompanyId == parentId || r.RelasiId == parentId))
                            .Select(r => r.RelasiId)
                            .Where(id => id.HasValue)
                            .Select(id => id!.Value)
                            .ToList();

                        var allowedNodeIds = new HashSet<int> { parentId };
                        foreach (var relId in relasiIds)
                        {
                            allowedNodeIds.Add(relId);
                        }

                        return emp.PerusahaanNodeId.HasValue && allowedNodeIds.Contains(emp.PerusahaanNodeId.Value);
                    }
                }
                
                return true;
            }).ToList();
        }

        [HttpGet]
        public async Task<IActionResult> ExportMitraIndeximExcel(int? year = null, int? month = null, bool onlyWithTarget = false)
        {
            int selectedYear = year ?? DateTime.Today.Year;
            int selectedMonth = (month.HasValue && month.Value >= 1 && month.Value <= 12) ? month.Value : DateTime.Today.Month;

            var monthNames = new[] { "", "Januari", "Februari", "Maret", "April", "Mei", "Juni", "Juli", "Agustus", "September", "Oktober", "November", "Desember" };
            var monthShort = new[] { "", "Jan", "Feb", "Mar", "Apr", "Mei", "Jun", "Jul", "Agu", "Sep", "Okt", "Nov", "Des" };
            string periodLabel = $"{monthNames[selectedMonth]} {selectedYear}";

            var excludedMaincons = new HashSet<int> { 1, 3, 4, 5 }; // Indexim (1), UDU (3), KPP (4), MGE (5)

            var indeximChildIdsFromRelations = await _context.PerusahaanHierarchyRelations.AsNoTracking()
                .Where(r => r.ParentCompanyId == 1 && r.ChildIsActive == true && r.ChildCompanyId.HasValue)
                .Select(r => r.ChildCompanyId!.Value)
                .ToListAsync();

            var indeximChildIdsFromDirectParent = await _context.Perusahaans.AsNoTracking()
                .Where(p => p.PerusahaanIndukId == 1 && p.StatusAktif)
                .Select(p => p.PerusahaanId)
                .ToListAsync();

            var subconIds = indeximChildIdsFromRelations
                .Concat(indeximChildIdsFromDirectParent)
                .Distinct()
                .Where(id => !excludedMaincons.Contains(id) && !ExcludedCompanies.IsExcluded(id))
                .ToList();

            var subconCompanies = await _context.Perusahaans.AsNoTracking()
                .Where(p => subconIds.Contains(p.PerusahaanId) && p.StatusAktif)
                .OrderBy(p => p.NamaPerusahaan)
                .ToListAsync();

            var startOfMonthM = new DateTime(selectedYear, selectedMonth, 1);
            var endOfMonthM = startOfMonthM.AddMonths(1).AddTicks(-1);

            var monthlyActionPlans = await GetMonthlyActionPlansAsync(selectedYear, selectedMonth);
            var allHazardsMonth = (await _context.HazardReports.AsNoTracking()
                .Where(h => !h.IsDeleted && h.PerusahaanId.HasValue && h.Tanggal >= startOfMonthM && h.Tanggal <= endOfMonthM && h.Nik != null)
                .Select(h => new { h.PerusahaanId, Nik = h.Nik!.Trim(), h.Tanggal, h.Waktu, h.Lokasi, h.StatusTemuan, Temuan = h.Temuan.Substring(0, 100) })
                .Distinct()
                .ToListAsync())
                .Select(h => new { h.PerusahaanId, h.StatusTemuan })
                .ToList();

            var hazardCounts = allHazardsMonth.GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var closedHazardCounts = allHazardsMonth.Where(h => IsClosedStatus(h.StatusTemuan)).GroupBy(h => h.PerusahaanId!.Value).ToDictionary(g => g.Key, g => g.Count());

            var rows = new List<(
                int Rank, int Id, string Kode, string Nama, string Pjo,
                int TotalEmps, int TargetEmps, int ActiveReporters,
                int TotalTgt, int TotalCap, int TotalRaw,
                double CapaianPct, double CloseRate, string Status,
                int HTgt, int HCap, int HRaw,
                int ITgt, int ICap, int IRaw,
                int StTgt, int StCap, int StRaw,
                int OTgt, int OCap, int ORaw,
                int CTgt, int CCap, int CRaw,
                int P5mTgt, int P5mRaw
            )>();

            foreach (var comp in subconCompanies)
            {
                var compEmps = await GetEmployeesComplianceData(comp.PerusahaanId, null, selectedYear, selectedMonth, 1, includeNonTarget: true);
                var targetEmps = compEmps.Where(e => (bool)e.isTargetSap).ToList();

                int totalEmps = compEmps.Count;
                int targetEmpsCount = targetEmps.Count;
                int activeReporters = compEmps.Count(e => (int)e.totalActualAll > 0);
                int totalRaw = compEmps.Sum(e => (int)e.totalActualAll);

                int hTgt = targetEmps.Sum(e => (int)e.hazard.target);
                int hCap = targetEmps.Sum(e => Math.Min((int)e.hazard.actual, (int)e.hazard.target));
                int hRaw = targetEmps.Sum(e => (int)e.hazard.actual);

                int iTgt = targetEmps.Sum(e => (int)e.inspeksi.target);
                int iCap = targetEmps.Sum(e => Math.Min((int)e.inspeksi.actual, (int)e.inspeksi.target));
                int iRaw = targetEmps.Sum(e => (int)e.inspeksi.actual);

                int stTgt = targetEmps.Sum(e => (int)e.safetyTalk.target);
                int stCap = targetEmps.Sum(e => Math.Min((int)e.safetyTalk.actual, (int)e.safetyTalk.target));
                int stRaw = targetEmps.Sum(e => (int)e.safetyTalk.actual);

                int oTgt = targetEmps.Sum(e => (int)e.observasi.target);
                int oCap = targetEmps.Sum(e => Math.Min((int)e.observasi.actual, (int)e.observasi.target));
                int oRaw = targetEmps.Sum(e => (int)e.observasi.actual);

                int cTgt = targetEmps.Sum(e => (int)e.coaching.target);
                int cCap = targetEmps.Sum(e => Math.Min((int)e.coaching.actual, (int)e.coaching.target));
                int cRaw = targetEmps.Sum(e => (int)e.coaching.actual);

                int p5mTgt = targetEmps.Sum(e => (int)e.p5m.target);
                int p5mRaw = compEmps.Sum(e => (int)e.p5m.actual);

                int totalTgt = hTgt + iTgt + stTgt + oTgt + cTgt;
                int totalCap = hCap + iCap + stCap + oCap + cCap;
                double capaianPct = totalTgt > 0 ? Math.Min(100.0, Math.Round((double)totalCap / totalTgt * 100.0, 1)) : 0.0;

                var compAp = monthlyActionPlans.Where(a => a.PerusahaanId == comp.PerusahaanId).ToList();
                int apT = compAp.Count;
                int apC = compAp.Count(a => IsClosedStatus(a.Status));
                int hzT = hazardCounts.TryGetValue(comp.PerusahaanId, out int hzv) ? hzv : 0;
                int hzC = closedHazardCounts.TryGetValue(comp.PerusahaanId, out int hzcv) ? hzcv : 0;
                int effApT = (apT >= hzT && apT > 0) ? apT : hzT;
                int effApC = (apT >= hzT && apT > 0) ? apC : hzC;
                double closeRate = effApT > 0 ? Math.Round(Math.Min(100.0, (double)effApC / effApT * 100.0), 1) : 100.0;

                string status = targetEmpsCount == 0 ? "BELUM ADA TARGET SAP"
                    : capaianPct >= 90.0 ? "EXCELLENT"
                    : capaianPct >= 70.0 ? "ON TRACK"
                    : capaianPct >= 40.0 ? "PERLU PERHATIAN"
                    : "KRITIS";

                rows.Add((
                    0, comp.PerusahaanId,
                    string.IsNullOrWhiteSpace(comp.KodePerusahaan) ? "-" : comp.KodePerusahaan.Trim(),
                    (comp.NamaPerusahaan ?? "Unknown").Trim(),
                    string.IsNullOrWhiteSpace(comp.NamaPjo) ? "-" : comp.NamaPjo.Trim(),
                    totalEmps, targetEmpsCount, activeReporters,
                    totalTgt, totalCap, totalRaw,
                    capaianPct, closeRate, status,
                    hTgt, hCap, hRaw,
                    iTgt, iCap, iRaw,
                    stTgt, stCap, stRaw,
                    oTgt, oCap, oRaw,
                    cTgt, cCap, cRaw,
                    p5mTgt, p5mRaw
                ));
            }

            if (onlyWithTarget)
            {
                rows = rows.Where(r => r.TargetEmps > 0).ToList();
            }

            rows = rows
                .OrderByDescending(r => r.TargetEmps > 0 ? 1 : 0)
                .ThenByDescending(r => r.CapaianPct)
                .ThenByDescending(r => r.TotalCap)
                .ThenByDescending(r => r.TotalRaw)
                .ThenByDescending(r => r.TotalEmps)
                .Select((r, idx) => (
                    idx + 1, r.Id, r.Kode, r.Nama, r.Pjo,
                    r.TotalEmps, r.TargetEmps, r.ActiveReporters,
                    r.TotalTgt, r.TotalCap, r.TotalRaw,
                    r.CapaianPct, r.CloseRate, r.Status,
                    r.HTgt, r.HCap, r.HRaw,
                    r.ITgt, r.ICap, r.IRaw,
                    r.StTgt, r.StCap, r.StRaw,
                    r.OTgt, r.OCap, r.ORaw,
                    r.CTgt, r.CCap, r.CRaw,
                    r.P5mTgt, r.P5mRaw
                ))
                .ToList();

            using var workbook = new XLWorkbook();
            var navy = XLColor.FromHtml("#0F2942");
            var slateDark = XLColor.FromHtml("#1E293B");
            var zebraFill = XLColor.FromHtml("#F1F5F9");
            var totalFill = XLColor.FromHtml("#E2E8F0");
            var borderClr = XLColor.FromHtml("#CBD5E1");

            (XLColor Bg, XLColor Fg) GetStatusStyle(string st) => st switch
            {
                "EXCELLENT" => (XLColor.FromHtml("#DCFCE7"), XLColor.FromHtml("#166534")),
                "ON TRACK" => (XLColor.FromHtml("#DBEAFE"), XLColor.FromHtml("#1E40AF")),
                "PERLU PERHATIAN" => (XLColor.FromHtml("#FEF3C7"), XLColor.FromHtml("#92400E")),
                "KRITIS" => (XLColor.FromHtml("#FEE2E2"), XLColor.FromHtml("#991B1B")),
                _ => (XLColor.FromHtml("#E2E8F0"), XLColor.FromHtml("#475569"))
            };

            void ApplyBanner(IXLWorksheet ws, int maxCol, string title, string subtitle)
            {
                ws.Range(1, 1, 1, maxCol).Merge().Value = title;
                ws.Range(2, 1, 2, maxCol).Merge().Value = subtitle;
                var r1 = ws.Range(1, 1, 1, maxCol);
                r1.Style.Fill.BackgroundColor = navy;
                r1.Style.Font.Bold = true;
                r1.Style.Font.FontSize = 15;
                r1.Style.Font.FontColor = XLColor.White;
                r1.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                r1.Style.Alignment.Indent = 1;
                var r2 = ws.Range(2, 1, 2, maxCol);
                r2.Style.Fill.BackgroundColor = navy;
                r2.Style.Font.Italic = true;
                r2.Style.Font.FontSize = 10;
                r2.Style.Font.FontColor = XLColor.FromHtml("#E2E8F0");
                r2.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                r2.Style.Alignment.Indent = 1;
                ws.Row(1).Height = 28;
                ws.Row(2).Height = 20;
            }

            var wsExec = workbook.Worksheets.Add("Executive Summary");
            var wsRank = workbook.Worksheets.Add("Klasemen Mitra Kerja");
            var wsProg = workbook.Worksheets.Add("Rincian Program SAP");
            var wsAct = workbook.Worksheets.Add("Prioritas Pembinaan");

            // SHEET 2: KLASEMEN MITRA KERJA
            ApplyBanner(wsRank, 14,
                "KLASEMEN PENCAPAIAN SAP — MITRA KERJA PT INDEXIM COALINDO",
                $"Periode: {periodLabel} (Export: {DateTime.Now:dd MMM yyyy HH:mm}) | Scope: {rows.Count} Mitra Kerja Child Indexim (Kecuali PT UDU, PT KPP, PT MGE & Excluded Companies)");

            var rankHeaders = new[] {
                "Rank", "Kode", "Nama Perusahaan Mitra", "Nama PJO",
                "Karyawan Aktif", "Wajib SAP", "Karyawan Lapor", "Partisipasi (%)",
                "Target SAP", "Capaian (Capped)", "Total Submit (Raw)",
                "Capaian SAP (%)", "Close Rate (%)", "Status Kinerja"
            };
            wsRank.Row(4).Height = 28;
            for (int c = 1; c <= rankHeaders.Length; c++)
            {
                var cell = wsRank.Cell(4, c);
                cell.Value = rankHeaders[c - 1];
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                cell.Style.Alignment.WrapText = true;
                cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                cell.Style.Border.OutsideBorderColor = borderClr;
            }

            int startR = 5;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                int rn = startR + i;
                wsRank.Row(rn).Height = 21;
                var rowBg = (i % 2 == 1) ? zebraFill : XLColor.White;

                wsRank.Cell(rn, 1).Value = r.Rank;
                wsRank.Cell(rn, 2).Value = r.Kode;
                wsRank.Cell(rn, 3).Value = r.Nama;
                wsRank.Cell(rn, 4).Value = r.Pjo;
                wsRank.Cell(rn, 5).Value = r.TotalEmps;
                wsRank.Cell(rn, 6).Value = r.TargetEmps;
                wsRank.Cell(rn, 7).Value = r.ActiveReporters;
                wsRank.Cell(rn, 8).FormulaA1 = $"=IF(E{rn}>0, ROUND(G{rn}/E{rn}, 3), 0)";
                wsRank.Cell(rn, 9).Value = r.TotalTgt;
                wsRank.Cell(rn, 10).Value = r.TotalCap;
                wsRank.Cell(rn, 11).Value = r.TotalRaw;
                wsRank.Cell(rn, 12).FormulaA1 = $"=IF(I{rn}>0, MIN(1, ROUND(J{rn}/I{rn}, 3)), 0)";
                wsRank.Cell(rn, 13).Value = r.CloseRate / 100.0;
                wsRank.Cell(rn, 14).Value = r.Status;

                for (int c = 1; c <= 14; c++)
                {
                    var cell = wsRank.Cell(rn, c);
                    cell.Style.Fill.BackgroundColor = rowBg;
                    cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    cell.Style.Border.OutsideBorderColor = borderClr;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    if (c == 1 || c == 2 || c == 14) cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    else if (c == 3 || c == 4) cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    else cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;

                    if (c == 1 || c == 3 || c == 12) cell.Style.Font.Bold = true;
                    if (c is 5 or 6 or 7 or 9 or 10 or 11) cell.Style.NumberFormat.Format = "#,##0";
                    if (c is 8 or 12 or 13) cell.Style.NumberFormat.Format = "0.0%";
                }

                var (sBg, sFg) = GetStatusStyle(r.Status);
                var sc = wsRank.Cell(rn, 14);
                sc.Style.Fill.BackgroundColor = sBg;
                sc.Style.Font.FontColor = sFg;
                sc.Style.Font.Bold = true;
                sc.Style.Font.FontSize = 9;
            }

            int endR = startR + rows.Count - 1;
            int totR = endR + 1;
            wsRank.Row(totR).Height = 24;
            wsRank.Cell(totR, 2).Value = "TOTAL";
            wsRank.Cell(totR, 3).FormulaA1 = $"=COUNTA(C{startR}:C{endR})&\" Perusahaan Mitra\"";
            wsRank.Cell(totR, 4).Value = "-";
            foreach (int c in new[] { 5, 6, 7, 9, 10, 11 })
            {
                string ltr = XLHelper.GetColumnLetterFromNumber(c);
                wsRank.Cell(totR, c).FormulaA1 = $"=SUM({ltr}{startR}:{ltr}{endR})";
                wsRank.Cell(totR, c).Style.NumberFormat.Format = "#,##0";
            }
            wsRank.Cell(totR, 8).FormulaA1 = $"=IF(E{totR}>0, G{totR}/E{totR}, 0)";
            wsRank.Cell(totR, 8).Style.NumberFormat.Format = "0.0%";
            wsRank.Cell(totR, 12).FormulaA1 = $"=IF(I{totR}>0, J{totR}/I{totR}, 0)";
            wsRank.Cell(totR, 12).Style.NumberFormat.Format = "0.0%";
            wsRank.Cell(totR, 13).FormulaA1 = $"=AVERAGE(M{startR}:M{endR})";
            wsRank.Cell(totR, 13).Style.NumberFormat.Format = "0.0%";
            var totRange = wsRank.Range(totR, 1, totR, 14);
            totRange.Style.Fill.BackgroundColor = totalFill;
            totRange.Style.Font.Bold = true;
            totRange.Style.Font.FontColor = navy;
            totRange.Style.Border.TopBorder = XLBorderStyleValues.Medium;
            totRange.Style.Border.BottomBorder = XLBorderStyleValues.Medium;

            wsRank.Range(startR, 12, endR, 13).AddConditionalFormat().ColorScale()
                .LowestValue(XLColor.FromHtml("#FCA5A5"))
                .Midpoint(XLCFContentType.Number, 0.7, XLColor.FromHtml("#FDE68A"))
                .HighestValue(XLColor.FromHtml("#86EFAC"));

            wsRank.SheetView.FreezeRows(4);
            wsRank.SheetView.FreezeColumns(3);
            wsRank.Range(4, 1, endR, 14).SetAutoFilter();
            var rankWidths = new[] { 7, 15, 42, 26, 14, 12, 14, 14, 12, 15, 16, 15, 14, 22 };
            for (int c = 1; c <= rankWidths.Length; c++) wsRank.Column(c).Width = rankWidths[c - 1];

            // SHEET 3: RINCIAN PROGRAM SAP
            ApplyBanner(wsProg, 20,
                "RINCIAN PENCAPAIAN PER PROGRAM SAP — MITRA KERJA PT INDEXIM COALINDO",
                $"Periode: {periodLabel} | Breakdown Target vs Aktual (Capped & Raw) pada 5 Program Wajib SAP + P5M");

            var progGroups = new[] {
                (1, 3, "IDENTITAS MITRA KERJA", "#0F2942"),
                (4, 6, "HAZARD REPORT", "#0F766E"),
                (7, 9, "INSPEKSI", "#1D4ED8"),
                (10, 12, "SAFETY TALK", "#7C3AED"),
                (13, 15, "OBSERVASI", "#B45309"),
                (16, 18, "COACHING", "#BE123C"),
                (19, 20, "P5M (TAMBAHAN)", "#475569")
            };
            wsProg.Row(4).Height = 22;
            wsProg.Row(5).Height = 24;
            foreach (var (sc, ec, title, hex) in progGroups)
            {
                var grpRng = wsProg.Range(4, sc, 4, ec).Merge();
                grpRng.Value = title;
                grpRng.Style.Fill.BackgroundColor = XLColor.FromHtml(hex);
                grpRng.Style.Font.Bold = true;
                grpRng.Style.Font.FontColor = XLColor.White;
                grpRng.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                grpRng.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }
            var progSub = new[] {
                "Rank", "Nama Perusahaan Mitra", "Wajib SAP",
                "Target", "Capped", "%",
                "Target", "Capped", "%",
                "Target", "Capped", "%",
                "Target", "Capped", "%",
                "Target", "Capped", "%",
                "Target", "Aktual"
            };
            for (int c = 1; c <= progSub.Length; c++)
            {
                var cell = wsProg.Cell(5, c);
                cell.Value = progSub[c - 1];
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }

            int pStart = 6;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                int rn = pStart + i;
                wsProg.Row(rn).Height = 20;
                var rowBg = (i % 2 == 1) ? zebraFill : XLColor.White;

                wsProg.Cell(rn, 1).Value = r.Rank;
                wsProg.Cell(rn, 2).Value = r.Nama;
                wsProg.Cell(rn, 3).Value = r.TargetEmps;
                wsProg.Cell(rn, 4).Value = r.HTgt; wsProg.Cell(rn, 5).Value = r.HCap; wsProg.Cell(rn, 6).FormulaA1 = $"=IF(D{rn}>0, E{rn}/D{rn}, \"-\")";
                wsProg.Cell(rn, 7).Value = r.ITgt; wsProg.Cell(rn, 8).Value = r.ICap; wsProg.Cell(rn, 9).FormulaA1 = $"=IF(G{rn}>0, H{rn}/G{rn}, \"-\")";
                wsProg.Cell(rn, 10).Value = r.StTgt; wsProg.Cell(rn, 11).Value = r.StCap; wsProg.Cell(rn, 12).FormulaA1 = $"=IF(J{rn}>0, K{rn}/J{rn}, \"-\")";
                wsProg.Cell(rn, 13).Value = r.OTgt; wsProg.Cell(rn, 14).Value = r.OCap; wsProg.Cell(rn, 15).FormulaA1 = $"=IF(M{rn}>0, N{rn}/M{rn}, \"-\")";
                wsProg.Cell(rn, 16).Value = r.CTgt; wsProg.Cell(rn, 17).Value = r.CCap; wsProg.Cell(rn, 18).FormulaA1 = $"=IF(P{rn}>0, Q{rn}/P{rn}, \"-\")";
                wsProg.Cell(rn, 19).Value = r.P5mTgt; wsProg.Cell(rn, 20).Value = r.P5mRaw;

                for (int c = 1; c <= 20; c++)
                {
                    var cell = wsProg.Cell(rn, c);
                    cell.Style.Fill.BackgroundColor = rowBg;
                    cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    cell.Style.Border.OutsideBorderColor = borderClr;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    if (c == 1) { cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; cell.Style.Font.Bold = true; }
                    else if (c == 2) { cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left; cell.Style.Font.Bold = true; }
                    else cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;

                    if (c is 6 or 9 or 12 or 15 or 18) cell.Style.NumberFormat.Format = "0.0%";
                    else if (c >= 3) cell.Style.NumberFormat.Format = "#,##0";
                }
            }
            int pEnd = pStart + rows.Count - 1;
            int pTot = pEnd + 1;
            wsProg.Row(pTot).Height = 24;
            wsProg.Cell(pTot, 2).Value = "TOTAL MITRA KERJA";
            for (int c = 3; c <= 20; c++)
            {
                string ltr = XLHelper.GetColumnLetterFromNumber(c);
                if (c is 6 or 9 or 12 or 15 or 18)
                {
                    string p1 = XLHelper.GetColumnLetterFromNumber(c - 2);
                    string p2 = XLHelper.GetColumnLetterFromNumber(c - 1);
                    wsProg.Cell(pTot, c).FormulaA1 = $"=IF({p1}{pTot}>0, {p2}{pTot}/{p1}{pTot}, 0)";
                    wsProg.Cell(pTot, c).Style.NumberFormat.Format = "0.0%";
                }
                else
                {
                    wsProg.Cell(pTot, c).FormulaA1 = $"=SUM({ltr}{pStart}:{ltr}{pEnd})";
                    wsProg.Cell(pTot, c).Style.NumberFormat.Format = "#,##0";
                }
            }
            var pTotRng = wsProg.Range(pTot, 1, pTot, 20);
            pTotRng.Style.Fill.BackgroundColor = totalFill;
            pTotRng.Style.Font.Bold = true;
            pTotRng.Style.Font.FontColor = navy;
            wsProg.SheetView.FreezeRows(5);
            wsProg.SheetView.FreezeColumns(3);
            wsProg.Range(5, 1, pEnd, 20).SetAutoFilter();
            wsProg.Column(1).Width = 7;
            wsProg.Column(2).Width = 40;
            wsProg.Column(3).Width = 11;
            for (int c = 4; c <= 20; c++) wsProg.Column(c).Width = 9;

            // SHEET 4: PRIORITAS PEMBINAAN
            ApplyBanner(wsAct, 10,
                "DAFTAR PRIORITAS PEMBINAAN & TAKE-UP ACTION — MITRA KERJA INDEXIM",
                $"Fokus pada Mitra dengan Capaian SAP < 70% atau Belum Memiliki Mapping Target SAP ({periodLabel})");

            var actHeaders = new[] {
                "No", "Nama Perusahaan Mitra", "Nama PJO", "Karyawan Aktif",
                "Wajib SAP", "Target SAP", "Capaian (Capped)", "Gap Laporan",
                "Capaian (%)", "Rekomendasi Tindak Lanjut"
            };
            wsAct.Row(4).Height = 26;
            for (int c = 1; c <= actHeaders.Length; c++)
            {
                var cell = wsAct.Cell(4, c);
                cell.Value = actHeaders[c - 1];
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                cell.Style.Alignment.WrapText = true;
            }

            var focusRows = rows
                .Where(r => r.TargetEmps == 0 || r.CapaianPct < 70.0)
                .OrderBy(r => (r.TargetEmps > 0 && r.CapaianPct < 40.0) ? 0 : (r.TargetEmps > 0 ? 1 : 2))
                .ThenBy(r => r.CapaianPct)
                .ThenByDescending(r => r.TotalEmps)
                .ToList();

            for (int i = 0; i < focusRows.Count; i++)
            {
                var r = focusRows[i];
                int rn = 5 + i;
                wsAct.Row(rn).Height = 24;
                var rowBg = (i % 2 == 1) ? zebraFill : XLColor.White;
                int gap = Math.Max(0, r.TotalTgt - r.TotalCap);
                string rekom = r.TargetEmps == 0
                    ? "Segera lakukan Mapping Jabatan & Target SAP karyawan aktif bersama PJO/HSE Mitra"
                    : r.CapaianPct == 0
                        ? "ESKALASI PJO: 0% capaian MTD; wajib coaching & verifikasi akun login karyawan"
                        : r.CapaianPct < 40.0
                            ? $"KRITIS: Kejar kekurangan {gap} laporan SAP & monitoring harian pengawas"
                            : $"Follow-up rutin: Perlu tambahan {gap} laporan SAP untuk mencapai target >= 70%";

                wsAct.Cell(rn, 1).Value = i + 1;
                wsAct.Cell(rn, 2).Value = r.Nama;
                wsAct.Cell(rn, 3).Value = r.Pjo;
                wsAct.Cell(rn, 4).Value = r.TotalEmps;
                wsAct.Cell(rn, 5).Value = r.TargetEmps;
                wsAct.Cell(rn, 6).Value = r.TotalTgt;
                wsAct.Cell(rn, 7).Value = r.TotalCap;
                wsAct.Cell(rn, 8).Value = gap;
                wsAct.Cell(rn, 9).Value = r.CapaianPct / 100.0;
                wsAct.Cell(rn, 10).Value = rekom;

                for (int c = 1; c <= 10; c++)
                {
                    var cell = wsAct.Cell(rn, c);
                    cell.Style.Fill.BackgroundColor = rowBg;
                    cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    cell.Style.Border.OutsideBorderColor = borderClr;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    if (c == 1) { cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; cell.Style.Font.Bold = true; }
                    else if (c is 2 or 3 or 10) { cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left; cell.Style.Alignment.WrapText = true; if (c == 2) cell.Style.Font.Bold = true; }
                    else cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    if (c is 4 or 5 or 6 or 7 or 8) cell.Style.NumberFormat.Format = "#,##0";
                }
                var (sBg, sFg) = GetStatusStyle(r.Status);
                var pCell = wsAct.Cell(rn, 9);
                pCell.Style.NumberFormat.Format = "0.0%";
                pCell.Style.Fill.BackgroundColor = sBg;
                pCell.Style.Font.FontColor = sFg;
                pCell.Style.Font.Bold = true;
            }
            wsAct.SheetView.FreezeRows(4);
            wsAct.SheetView.FreezeColumns(2);
            if (focusRows.Count > 0) wsAct.Range(4, 1, 4 + focusRows.Count, 10).SetAutoFilter();
            var actWidths = new[] { 6, 40, 24, 14, 12, 12, 15, 13, 13, 55 };
            for (int c = 1; c <= actWidths.Length; c++) wsAct.Column(c).Width = actWidths[c - 1];

            // SHEET 1: EXECUTIVE SUMMARY
            ApplyBanner(wsExec, 10,
                "EXECUTIVE DASHBOARD — PENCAPAIAN SAP MITRA KERJA PT INDEXIM COALINDO",
                $"Periode: {periodLabel} (Export: {DateTime.Now:dd MMM yyyy HH:mm}) | Pengecualian: PT Indexim Coalindo (Internal), PT UDU, PT KPP, PT MGE");

            var kpis = new[] {
                (1, 2, "TOTAL MITRA KERJA", $"=COUNTA('Klasemen Mitra Kerja'!C{startR}:C{endR})", "#,##0", "#0F2942"),
                (3, 4, "KARYAWAN WAJIB SAP", $"='Klasemen Mitra Kerja'!F{totR}", "#,##0", "#0F766E"),
                (5, 6, "CAPAIAN SAP AGREGAT", $"='Klasemen Mitra Kerja'!L{totR}", "0.0%", "#1D4ED8"),
                (7, 8, "TOTAL REALISASI / TARGET", $"='Klasemen Mitra Kerja'!J{totR}&\" / \"&'Klasemen Mitra Kerja'!I{totR}", "@", "#7C3AED"),
                (9, 10, "RATA-RATA CLOSE RATE", $"='Klasemen Mitra Kerja'!M{totR}", "0.0%", "#047857")
            };
            wsExec.Row(4).Height = 20;
            wsExec.Row(5).Height = 30;
            foreach (var (cs, ce, lbl, formula, fmt, hex) in kpis)
            {
                var hRng = wsExec.Range(4, cs, 4, ce).Merge();
                hRng.Value = lbl;
                hRng.Style.Fill.BackgroundColor = XLColor.FromHtml(hex);
                hRng.Style.Font.Bold = true;
                hRng.Style.Font.FontSize = 9;
                hRng.Style.Font.FontColor = XLColor.White;
                hRng.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                hRng.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                var vRng = wsExec.Range(5, cs, 5, ce).Merge();
                wsExec.Cell(5, cs).FormulaA1 = formula;
                vRng.Style.Fill.BackgroundColor = XLColor.FromHtml("#F8FAFC");
                vRng.Style.Font.Bold = true;
                vRng.Style.Font.FontSize = 15;
                vRng.Style.Font.FontColor = XLColor.FromHtml(hex);
                vRng.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                vRng.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                vRng.Style.NumberFormat.Format = fmt;
                wsExec.Range(4, cs, 5, ce).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            }

            wsExec.Cell(8, 1).Value = "DISTRIBUSI KATEGORI KINERJA MITRA";
            wsExec.Cell(8, 1).Style.Font.Bold = true;
            wsExec.Cell(8, 1).Style.Font.FontColor = navy;
            wsExec.Cell(8, 6).Value = "RINGKASAN CAPAIAN PER PROGRAM SAP (AGREGAT)";
            wsExec.Cell(8, 6).Style.Font.Bold = true;
            wsExec.Cell(8, 6).Style.Font.FontColor = navy;

            var distHdrs = new[] { "Kategori Kinerja", "Rentang Capaian", "Jumlah Mitra", "Proporsi" };
            for (int c = 1; c <= 4; c++)
            {
                var cell = wsExec.Cell(9, c);
                cell.Value = distHdrs[c - 1];
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }
            var distCats = new[] {
                ("EXCELLENT", ">= 90%"),
                ("ON TRACK", "70% - 89.9%"),
                ("PERLU PERHATIAN", "40% - 69.9%"),
                ("KRITIS", "< 40%"),
                ("BELUM ADA TARGET SAP", "Wajib SAP = 0")
            };
            for (int i = 0; i < distCats.Length; i++)
            {
                int rn = 10 + i;
                var (cat, rng) = distCats[i];
                var (sBg, sFg) = GetStatusStyle(cat);
                wsExec.Cell(rn, 1).Value = cat;
                wsExec.Cell(rn, 1).Style.Fill.BackgroundColor = sBg;
                wsExec.Cell(rn, 1).Style.Font.FontColor = sFg;
                wsExec.Cell(rn, 1).Style.Font.Bold = true;
                wsExec.Cell(rn, 2).Value = rng;
                wsExec.Cell(rn, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                wsExec.Cell(rn, 3).FormulaA1 = $"=COUNTIF('Klasemen Mitra Kerja'!$N${startR}:$N${endR}, A{rn})";
                wsExec.Cell(rn, 3).Style.NumberFormat.Format = "#,##0";
                wsExec.Cell(rn, 3).Style.Font.Bold = true;
                wsExec.Cell(rn, 4).FormulaA1 = $"=IF(SUM($C$10:$C$14)>0, C{rn}/SUM($C$10:$C$14), 0)";
                wsExec.Cell(rn, 4).Style.NumberFormat.Format = "0.0%";
            }

            var pSumHdrs = new[] { "Program SAP", "Total Target", "Total Capped", "Total Raw", "Capaian (%)" };
            for (int i = 0; i < pSumHdrs.Length; i++)
            {
                var cell = wsExec.Cell(9, 6 + i);
                cell.Value = pSumHdrs[i];
                cell.Style.Fill.BackgroundColor = slateDark;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }
            var pMap = new[] {
                ("Hazard Report", "D", "E", rows.Sum(r => r.HRaw)),
                ("Inspeksi", "G", "H", rows.Sum(r => r.IRaw)),
                ("Safety Talk", "J", "K", rows.Sum(r => r.StRaw)),
                ("Observasi", "M", "N", rows.Sum(r => r.ORaw)),
                ("Coaching", "P", "Q", rows.Sum(r => r.CRaw))
            };
            for (int i = 0; i < pMap.Length; i++)
            {
                int rn = 10 + i;
                var (pName, tCol, cCol, rawSum) = pMap[i];
                wsExec.Cell(rn, 6).Value = pName; wsExec.Cell(rn, 6).Style.Font.Bold = true;
                wsExec.Cell(rn, 7).FormulaA1 = $"='Rincian Program SAP'!{tCol}{pTot}"; wsExec.Cell(rn, 7).Style.NumberFormat.Format = "#,##0";
                wsExec.Cell(rn, 8).FormulaA1 = $"='Rincian Program SAP'!{cCol}{pTot}"; wsExec.Cell(rn, 8).Style.NumberFormat.Format = "#,##0";
                wsExec.Cell(rn, 9).Value = rawSum; wsExec.Cell(rn, 9).Style.NumberFormat.Format = "#,##0";
                wsExec.Cell(rn, 10).FormulaA1 = $"=IF(G{rn}>0, H{rn}/G{rn}, 0)"; wsExec.Cell(rn, 10).Style.NumberFormat.Format = "0.0%"; wsExec.Cell(rn, 10).Style.Font.Bold = true;
            }

            // Top 5 Terbaik & Top 5 Pembinaan
            wsExec.Cell(17, 1).Value = "TOP 5 MITRA KERJA TERBAIK (WAJIB SAP > 0)";
            wsExec.Cell(17, 1).Style.Font.Bold = true; wsExec.Cell(17, 1).Style.Font.FontColor = navy;
            wsExec.Cell(17, 6).Value = "TOP 5 MITRA PRIORITAS PEMBINAAN (WAJIB SAP > 0)";
            wsExec.Cell(17, 6).Style.Font.Bold = true; wsExec.Cell(17, 6).Style.Font.FontColor = navy;
            var t5Hdrs = new[] { "Rank", "Nama Mitra", "Wajib SAP", "Capaian (%)", "Close Rate (%)" };
            for (int i = 0; i < 5; i++)
            {
                var c1 = wsExec.Cell(18, 1 + i); c1.Value = t5Hdrs[i]; c1.Style.Fill.BackgroundColor = XLColor.FromHtml("#0F766E"); c1.Style.Font.Bold = true; c1.Style.Font.FontColor = XLColor.White; c1.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                var c2 = wsExec.Cell(18, 6 + i); c2.Value = t5Hdrs[i]; c2.Style.Fill.BackgroundColor = XLColor.FromHtml("#991B1B"); c2.Style.Font.Bold = true; c2.Style.Font.FontColor = XLColor.White; c2.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }
            var targetedList = rows.Where(r => r.TargetEmps > 0).ToList();
            var top5List = targetedList.Take(5).ToList();
            var bot5List = targetedList.OrderBy(r => r.CapaianPct).ThenByDescending(r => r.TotalTgt).Take(5).ToList();
            for (int i = 0; i < 5; i++)
            {
                int rn = 19 + i;
                if (i < top5List.Count)
                {
                    var r = top5List[i];
                    wsExec.Cell(rn, 1).Value = r.Rank; wsExec.Cell(rn, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsExec.Cell(rn, 2).Value = r.Nama;
                    wsExec.Cell(rn, 3).Value = r.TargetEmps; wsExec.Cell(rn, 3).Style.NumberFormat.Format = "#,##0";
                    wsExec.Cell(rn, 4).Value = r.CapaianPct / 100.0; wsExec.Cell(rn, 4).Style.NumberFormat.Format = "0.0%"; wsExec.Cell(rn, 4).Style.Font.Bold = true;
                    wsExec.Cell(rn, 5).Value = r.CloseRate / 100.0; wsExec.Cell(rn, 5).Style.NumberFormat.Format = "0.0%";
                }
                if (i < bot5List.Count)
                {
                    var r = bot5List[i];
                    wsExec.Cell(rn, 6).Value = r.Rank; wsExec.Cell(rn, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    wsExec.Cell(rn, 7).Value = r.Nama;
                    wsExec.Cell(rn, 8).Value = r.TargetEmps; wsExec.Cell(rn, 8).Style.NumberFormat.Format = "#,##0";
                    wsExec.Cell(rn, 9).Value = r.CapaianPct / 100.0; wsExec.Cell(rn, 9).Style.NumberFormat.Format = "0.0%"; wsExec.Cell(rn, 9).Style.Font.Bold = true;
                    wsExec.Cell(rn, 10).Value = r.CloseRate / 100.0; wsExec.Cell(rn, 10).Style.NumberFormat.Format = "0.0%";
                }
            }
            wsExec.Range(9, 1, 14, 4).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            wsExec.Range(9, 1, 14, 4).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            wsExec.Range(9, 6, 14, 10).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            wsExec.Range(9, 6, 14, 10).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            wsExec.Range(18, 1, 23, 5).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            wsExec.Range(18, 1, 23, 5).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            wsExec.Range(18, 6, 23, 10).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            wsExec.Range(18, 6, 23, 10).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

            var execWidths = new[] { 24, 16, 14, 13, 4, 20, 14, 14, 14, 14 };
            for (int c = 1; c <= execWidths.Length; c++) wsExec.Column(c).Width = execWidths[c - 1];

            foreach (var ws in workbook.Worksheets)
            {
                ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
                ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
                ws.PageSetup.FitToPages(1, 0);
            }

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            var content = stream.ToArray();
            string fileName = $"Pencapaian_SAP_Mitra_Indexim_{monthShort[selectedMonth]}_{selectedYear}.xlsx";
            return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
        }
    }

    public class CompanyLeaderboardViewModel
    {
        public int CompanyId { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public int ActiveEmployees { get; set; }
        public int TotalSubmissions { get; set; }
        public int TargetSubmissions { get; set; }
        public double AchievementRate { get; set; }
    }

    public class MonthlyTrendViewModel
    {
        public string MonthLabel { get; set; } = string.Empty;
        public int Hazards { get; set; }
        public int Inspections { get; set; }
        public int SafetyTalks { get; set; }
        public int P5ms { get; set; }
        public int Observations { get; set; }
        public int Coachings { get; set; }
        public int TotalSap { get; set; }
        public int Incidents { get; set; }
    }

    public class UncompliantEmployeeViewModel
    {
        public string Nik { get; set; } = string.Empty;
        public string Nama { get; set; } = string.Empty;
        public string Departemen { get; set; } = string.Empty;
        public string Perusahaan { get; set; } = string.Empty;
        public int SubmissionCount { get; set; }
    }

    public class PerformanceHistoryViewModel
    {
        public string Type { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public DateTime Date { get; set; }
        public string Nik { get; set; } = string.Empty;
        public string User { get; set; } = string.Empty;
    }

    public class GeoSafetyPointViewModel
    {
        public int Id { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }
        public string Tanggal { get; set; } = string.Empty;
        public string Nama { get; set; } = string.Empty;
        public string? Area { get; set; }
        public string? Detail { get; set; }
        public string? Resiko { get; set; }
        public string? Status { get; set; }
        public string? PhotoUrl { get; set; }
    }

    public class GeoSafetyRadarViewModel
    {
        public List<GeoSafetyPointViewModel> HazardPoints { get; set; } = new List<GeoSafetyPointViewModel>();
        public List<GeoSafetyPointViewModel> InspectionPoints { get; set; } = new List<GeoSafetyPointViewModel>();
        public List<GeoSafetyPointViewModel> P5mPoints { get; set; } = new List<GeoSafetyPointViewModel>();
        public List<GeoSafetyPointViewModel> SafetyTalkPoints { get; set; } = new List<GeoSafetyPointViewModel>();
        public List<string> GeoAreaOptions { get; set; } = new List<string>();
        public string? SelectedGeoArea { get; set; }
    }

    public class CompanyHierarchyNode
    {
        public int CompanyId { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public int? ParentCompanyId { get; set; }
        
        // Own stats
        public int OwnEmployees { get; set; }
        public int OwnSubmissions { get; set; }
        public int OwnTarget { get; set; }
        public double OwnAchievementRate { get; set; }
        public int OwnWeeklyHazards { get; set; }
        public int OwnWeeklyTarget { get; set; }
        public int OwnYtdHazards { get; set; }
        public int OwnYtdTarget { get; set; }
        public double OwnWeeklyAchievementRate { get; set; }
        public double OwnMonthlyAchievementRate { get; set; }
        public double OwnYtdAchievementRate { get; set; }

        // Cumulative (Group) stats
        public int CumulativeEmployees { get; set; }
        public int CumulativeSubmissions { get; set; }
        public int CumulativeTarget { get; set; }
        public double CumulativeAchievementRate { get; set; }
        public int CumulativeWeeklyHazards { get; set; }
        public int CumulativeWeeklyTarget { get; set; }
        public int CumulativeYtdHazards { get; set; }
        public int CumulativeYtdTarget { get; set; }
        public double CumulativeWeeklyAchievementRate { get; set; }
        public double CumulativeMonthlyAchievementRate { get; set; }
        public double CumulativeYtdAchievementRate { get; set; }

        public List<DepartmentAchievementViewModel> DepartmentAchievements { get; set; } = new List<DepartmentAchievementViewModel>();

        public List<CompanyHierarchyNode> Children { get; set; } = new List<CompanyHierarchyNode>();
    }

    public class DepartmentAchievementViewModel
    {
        public string DepartmentName { get; set; } = string.Empty;
        public int EmployeeCount { get; set; }
        public int TotalTarget { get; set; }
        public double YtdAchievementRate { get; set; }
        public double MtdAchievementRate { get; set; }
        public double WeeklyAchievementRate { get; set; }

        public double YtdHazardRate { get; set; }
        public double YtdInspeksiRate { get; set; }
        public double YtdSafetyTalkRate { get; set; }
        public double YtdP5mRate { get; set; }
        public double YtdObservasiRate { get; set; }
        public double YtdCoachingRate { get; set; }

        public double MtdHazardRate { get; set; }
        public double MtdInspeksiRate { get; set; }
        public double MtdSafetyTalkRate { get; set; }
        public double MtdP5mRate { get; set; }
        public double MtdCloseRate { get; set; } = 100.0;
        public double MtdObservasiRate { get; set; }
        public double MtdCoachingRate { get; set; }
        public double YtdCloseRate { get; set; } = 100.0;

        // 4-Pillar PTS Scoring
        public double ScoreCloseRate { get; set; }
        public double ScoreKualitas { get; set; } = 100.0;
        public double ScoreCapaian { get; set; }
        public double ScoreSkalaBeban { get; set; }
        public double PtsClose { get; set; }
        public double PtsKualitas { get; set; }
        public double PtsCapaian { get; set; }
        public double PtsBeban { get; set; }
        public double TotalScore { get; set; }
        public int MaxTargetDept { get; set; }

        // Raw counts for 6 programs
        public int TotalActual { get; set; }
        public int HazardActual { get; set; }
        public int HazardTarget { get; set; }
        public int InspeksiActual { get; set; }
        public int InspeksiTarget { get; set; }
        public int SafetyTalkActual { get; set; }
        public int SafetyTalkTarget { get; set; }
        public int ObservasiActual { get; set; }
        public int ObservasiTarget { get; set; }
        public int CoachingActual { get; set; }
        public int CoachingTarget { get; set; }
        public int P5mActual { get; set; }
        public int P5mTarget { get; set; }
        public int ApTotal { get; set; }
        public int ApClosed { get; set; }
    }

    public class ComplianceEmployeeViewModel
    {
        public string KaryawanName { get; set; } = string.Empty;
        public string Nik { get; set; } = string.Empty;
        public string DepartmentName { get; set; } = string.Empty;
        public string JabatanName { get; set; } = string.Empty;
        public int CompanyId { get; set; }
        public int MtdTotalTarget { get; set; }
        public int MtdTotalActual { get; set; }
        public double ComplianceRate { get; set; }
        public ComplianceItemDetail Hazard { get; set; } = new();
        public ComplianceItemDetail Inspeksi { get; set; } = new();
        public ComplianceItemDetail SafetyTalk { get; set; } = new();
        public ComplianceItemDetail Observasi { get; set; } = new();
        public ComplianceItemDetail Coaching { get; set; } = new();
        public ComplianceItemDetail P5m { get; set; } = new();
    }

    public class ComplianceItemDetail
    {
        public int Target { get; set; }
        public int Actual { get; set; }
    }

    public class ComplianceGroupStatViewModel
    {
        public string GroupName { get; set; } = string.Empty;
        public int TotalCreated { get; set; }
        public int OpenCount { get; set; }
        public int ClosedCount { get; set; }
        public double ClosureRate => TotalCreated > 0 ? Math.Round((double)ClosedCount / TotalCreated * 100.0, 1) : 0;
    }

    public class MainconGroupComparisonViewModel
    {
        public int MainconId { get; set; }
        public string MainconName { get; set; } = string.Empty;
        public string Category { get; set; } = "Utama"; // "Utama", "Mitra", "Total"
        public string ParentGroup { get; set; } = string.Empty; // "INDEXIM", "KPP", "UDU", "MGE"
        public int SortOrder { get; set; }
        public int TotalEmployees { get; set; }
        public int EmployeesWithTargetCount { get; set; }
        public List<string> ChildCompanyNames { get; set; } = new();
        public List<string> UncompliantChildCompanyNames { get; set; } = new();
        public List<string> NoTargetChildCompanyNames { get; set; } = new();
        public double SapSubmissionRate { get; set; }
        public double ActionPlanClosureRate { get; set; }
        public int TotalActionPlans { get; set; }
        public int ClosedActionPlans { get; set; }
        public int OpenActionPlans { get; set; }
        public double OverallComplianceRate { get; set; }
        public double HazardComplianceRate { get; set; }
        public double InspeksiComplianceRate { get; set; }
        public double SafetyTalkComplianceRate { get; set; }
        public double ObservasiComplianceRate { get; set; }
        public double CoachingComplianceRate { get; set; }

        public int TargetHazard { get; set; }
        public int ActualHazard { get; set; }
        public int TargetInspeksi { get; set; }
        public int ActualInspeksi { get; set; }
        public int TargetSafetyTalk { get; set; }
        public int ActualSafetyTalk { get; set; }
        public int TargetObservasi { get; set; }
        public int ActualObservasi { get; set; }
        public int TargetCoaching { get; set; }
        public int ActualCoaching { get; set; }
    }

    public class MostActiveSubconViewModel
    {
        public int PerusahaanId { get; set; }
        public string PerusahaanName { get; set; } = string.Empty;
        public string ParentCompanyName { get; set; } = string.Empty;
        public int ParentCompanyId { get; set; }
        public int TotalEmployees { get; set; }
        public int EmployeesWithTarget { get; set; }
        public double ComplianceRate { get; set; }
        public int TotalSubmissions { get; set; }
        public int TargetSubmissions { get; set; }
    }

    public class MainconPerformanceReportViewModel
    {
        public int MainconId { get; set; }
        public string MainconName { get; set; } = string.Empty;
        public int TotalEmployees { get; set; }
        public int EmployeesWithTarget { get; set; }
        public double OverallComplianceRate { get; set; }
        public int TotalSubmissions { get; set; }
        
        public double HazardRate { get; set; }
        public double InspeksiRate { get; set; }
        public double SafetyTalkRate { get; set; }
        public double ObservasiRate { get; set; }
        public double CoachingRate { get; set; }

        public List<SubconPerformanceViewModel> SubconPerformances { get; set; } = new();
    }

    public class SubconPerformanceViewModel
    {
        public int PerusahaanId { get; set; }
        public string PerusahaanName { get; set; } = string.Empty;
        public bool IsMaincon { get; set; }
        public int TotalEmployees { get; set; }
        public int EmployeesWithTarget { get; set; }
        public double OverallComplianceRate { get; set; }
        public int TotalSubmissions { get; set; }

        public int ActualHazard { get; set; }
        public int TargetHazard { get; set; }
        public int ActualInspeksi { get; set; }
        public int TargetInspeksi { get; set; }
        public int ActualSafetyTalk { get; set; }
        public int TargetSafetyTalk { get; set; }
        public int ActualObservasi { get; set; }
        public int TargetObservasi { get; set; }
        public int ActualCoaching { get; set; }
        public int TargetCoaching { get; set; }
    }

    public class ActionPlanSummaryItem
    {
        public string? Nik { get; set; }
        public string? NikPic { get; set; }
        public string? NikPja { get; set; }
        public string? Departemen { get; set; }
        public string? DepartemenPic { get; set; }
        public string? DepartemenPja { get; set; }
        public int? PerusahaanId { get; set; }
        public string? Status { get; set; }
    }

    public class SapReportTimestampItem
    {
        public string Nik { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
        public string Tipe { get; set; } = string.Empty;
    }

    public class MonthlyComplianceCacheData
    {
        public List<string> Hazards { get; set; } = new();
        public List<string> HazardsClosed { get; set; } = new();
        public List<string> ActionPlansAll { get; set; } = new();
        public List<string> ActionPlansClosed { get; set; } = new();
        public List<ActionPlanSummaryItem> ActionPlansRaw { get; set; } = new();
        public List<string> Inspections { get; set; } = new();
        public List<string> SafetyTalks { get; set; } = new();
        public List<string> P5ms { get; set; } = new();
        public List<string> Coachings { get; set; } = new();
        public List<string> Observations { get; set; } = new();
        public List<SapReportTimestampItem> AllReportsTimeline { get; set; } = new();
    }

    public class AreaRiskSubLocationViewModel
    {
        public string DetailLokasi { get; set; } = string.Empty;
        public int? PerusahaanId { get; set; }
        public string PerusahaanName { get; set; } = string.Empty;
        public int TotalReports { get; set; }
        public int HighRisk { get; set; }
        public int MediumRisk { get; set; }
        public int LowRisk { get; set; }
        public int OpenCount { get; set; }
        public int ClosedCount { get; set; }
        public double CloseRate { get; set; }
        public int DangerScore { get; set; }
        public string DangerLevel { get; set; } = "Rendah";
        public string DangerBadgeClass { get; set; } = "risk-badge-low";
        public string TopReporterName { get; set; } = "-";
        public string TopReporterDept { get; set; } = "-";
        public int TopReporterCount { get; set; }
        public string PjaName { get; set; } = "-";
    }

    public class AreaRiskItemViewModel
    {
        public int Rank { get; set; }
        public string AreaName { get; set; } = string.Empty;
        public List<string> Companies { get; set; } = new();
        public int SubLocationsCount { get; set; }
        public int TotalReports { get; set; }
        public int HighRisk { get; set; }
        public int MediumRisk { get; set; }
        public int LowRisk { get; set; }
        public int OpenCount { get; set; }
        public int ClosedCount { get; set; }
        public double CloseRate { get; set; }
        public int DangerScore { get; set; }
        public string DangerLevel { get; set; } = "Rendah";
        public string DangerBadgeClass { get; set; } = "risk-badge-low";
        public string TopReporterName { get; set; } = "-";
        public string TopReporterNik { get; set; } = "-";
        public string TopReporterDept { get; set; } = "-";
        public int TopReporterCount { get; set; }
        public string PjaName { get; set; } = "-";
        public string PjaNik { get; set; } = "-";
        public List<AreaRiskSubLocationViewModel> SubLocations { get; set; } = new();
    }

    public class LeagueAwardsViewModel
    {
        public int Year { get; set; }
        public int Month { get; set; }
        public DepartmentAchievementViewModel? BestDept { get; set; }
        public DepartmentAchievementViewModel? WorstDept { get; set; }
        public List<DepartmentAchievementViewModel> TopDepts { get; set; } = new();
        public List<DepartmentAchievementViewModel> BottomDepts { get; set; } = new();

        public AwardCompanyItem? BestMaincon { get; set; }
        public List<AwardCompanyItem> TopMaincons { get; set; } = new();
        public List<AwardCompanyItem> WorstMainconRedZone { get; set; } = new();
        public List<AwardCompanyItem> WorstMainconActive { get; set; } = new();

        public AwardCompanyItem? BestSubcon { get; set; }
        public List<AwardCompanyItem> TopSubcons { get; set; } = new();
        public List<AwardCompanyItem> WorstSubconRedZone { get; set; } = new();
        public List<AwardCompanyItem> WorstSubconActive { get; set; } = new();

        public List<AwardEmployeeItem> IndeximTop3 { get; set; } = new();
        public List<MainconAwardGroupViewModel> MainconGroups { get; set; } = new();
    }

    public class AwardCompanyItem
    {
        public int CompanyId { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public string PjoName { get; set; } = string.Empty;
        public int? TipePerusahaanId { get; set; }
        public int EmployeeCount { get; set; }
        public int TotalTarget { get; set; }
        public int TotalActual { get; set; }
        public double MtdAchievementRate { get; set; }
        public double MtdCloseRate { get; set; }
        public double ScoreKualitas { get; set; }
        public double ScoreSkalaBeban { get; set; }
        public double TotalScore { get; set; }
    }

    public class AwardEmployeeItem
    {
        public string Nik { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int CompanyId { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public string DepartmentName { get; set; } = string.Empty;
        public string JabatanName { get; set; } = string.Empty;
        public int TotalTarget { get; set; }
        public int TotalActual { get; set; }
        public int TotalActualAll { get; set; }
        public int OnsiteDays { get; set; }
        public double ComplianceRate { get; set; }
        public double CloseRate { get; set; }
        public double ScoreKualitas { get; set; }
        public double ScoreSkalaBeban { get; set; }
        public double TotalScore { get; set; }
    }

    public class MainconAwardGroupViewModel
    {
        public int CompanyId { get; set; }
        public string ShortCode { get; set; } = string.Empty;
        public string CompanyName { get; set; } = string.Empty;
        public List<DepartmentAchievementViewModel> TopDepts { get; set; } = new();
        public List<AwardEmployeeItem> TopIndividuals { get; set; } = new();
        public List<string> MitraIntiNames { get; set; } = new();
        public List<AwardEmployeeItem> TopMitraIntiEmployees { get; set; } = new();
        public List<AwardCompanyItem> TopMitraNonIntiCompanies { get; set; } = new();
        public List<AwardEmployeeItem> TopMitraNonIntiEmployees { get; set; } = new();
    }
}
