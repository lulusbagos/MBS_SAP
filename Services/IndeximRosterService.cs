using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MBS_SAP.Services
{
    public class IndeximRosterMonthSummary
    {
        public string Nik { get; set; } = string.Empty;
        public int Year { get; set; }
        public int Month { get; set; }
        public int TotalDaysInMonth { get; set; }
        public int WorkDays { get; set; }
        public int OffDays { get; set; }
        public bool HasOneRoster { get; set; }
        public Dictionary<DateTime, string> DailyStatuses { get; set; } = new();
        public Dictionary<DateTime, string> DailyCategories { get; set; } = new();
    }

    public class IndeximRosterCycleInfo
    {
        public string Nik { get; set; } = string.Empty;
        public DateTime? AwalDinas { get; set; }
        public DateTime? AkhirDinas { get; set; }
        public DateTime? AwalCuti { get; set; }
        public DateTime? AkhirCuti { get; set; }
    }

    /// <summary>
    /// Service terisolasi KHUSUS untuk karyawan PT INDEXIM COALINDO (id_perusahaan = 1).
    /// Menarik dan mengagregasi data roster harian dari [DB_ONE].[dbo].[tbl_m_roster_detail].
    /// Status berkategori WORK dihitung sebagai hari onsite / dinas.
    /// Status berkategori OFF dihitung sebagai hari cuti / offsite.
    /// Mitra kerja lain tidak menggunakan layanan ini.
    /// </summary>
    public class IndeximRosterService
    {
        private readonly IConfiguration _configuration;
        private readonly IMemoryCache _cache;
        private readonly ILogger<IndeximRosterService> _logger;

        public const int IndeximCompanyId = 1;

        public IndeximRosterService(
            IConfiguration configuration,
            IMemoryCache cache,
            ILogger<IndeximRosterService> logger)
        {
            _configuration = configuration;
            _cache = cache;
            _logger = logger;
        }

        public bool IsIndexim(int? idPerusahaan, string? namaPerusahaan = null)
        {
            if (idPerusahaan.HasValue && idPerusahaan.Value == IndeximCompanyId) return true;
            if (!string.IsNullOrEmpty(namaPerusahaan) && namaPerusahaan.Contains("INDEXIM", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public string GetCacheKey(int year, int month) => $"IndeximRosterSummaries_{year}_{month}";
        public string GetCycleCacheKey(DateTime refDate) => $"IndeximRosterCycles_{refDate:yyyyMMdd}";

        public void InvalidateCache(int? year = null, int? month = null)
        {
            _cache.Remove(GetCycleCacheKey(DateTime.Today));
            if (year.HasValue && month.HasValue)
            {
                _cache.Remove(GetCacheKey(year.Value, month.Value));
            }
            else
            {
                var now = DateTime.Today;
                _cache.Remove(GetCacheKey(now.Year, now.Month));
                var prev = now.AddMonths(-1);
                _cache.Remove(GetCacheKey(prev.Year, prev.Month));
                var next = now.AddMonths(1);
                _cache.Remove(GetCacheKey(next.Year, next.Month));
            }
        }

        public async Task<Dictionary<string, IndeximRosterMonthSummary>> GetIndeximRosterSummariesAsync(int year, int month)
        {
            var cacheKey = GetCacheKey(year, month);
            if (_cache.TryGetValue(cacheKey, out Dictionary<string, IndeximRosterMonthSummary>? cached) && cached != null)
            {
                return cached;
            }

            var result = new Dictionary<string, IndeximRosterMonthSummary>(StringComparer.OrdinalIgnoreCase);
            int daysInMonth = DateTime.DaysInMonth(year, month);
            var startDate = new DateTime(year, month, 1);
            var endDate = new DateTime(year, month, daysInMonth);

            var connStr = _configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrEmpty(connStr))
            {
                _logger.LogWarning("IndeximRosterService: DefaultConnection string is empty.");
                return result;
            }

            try
            {
                using var conn = new SqlConnection(connStr);
                await conn.OpenAsync();

                const string sql = @"
                    SELECT 
                        r.nik,
                        r.working_date,
                        r.status,
                        CASE 
                            WHEN r.status = 'Travel Day' OR r.status LIKE '%Travel%' THEN 'OFF'
                            WHEN k.kategori = 'WORK' THEN 'WORK'
                            WHEN k.kategori = 'OFF' THEN 'OFF'
                            WHEN r.status IN ('07:00-19:00', '19:00-07:00', '06:00-18:00', '06:30-18:30', 
                                              '18:00-06:00', '18:30-06:30', '15:00-23:00', '04:00-12:00', 
                                              '05:00-13:00', '07:00-17:00', 'IC_0700-1900', 'IC_1900-0700', 
                                              'IC_0600-1800', 'IC_0630-1830', 'IC_1830-0630', 'IC_LONG_SHIFT', 
                                              'IC_LONG_SHIFT_2', 'TGS', 'Tugas', 'SIANG', 'MALAM', 'SH_65') THEN 'WORK'
                            ELSE 'OFF'
                        END AS classified_type
                    FROM DB_ONE.dbo.tbl_m_roster_detail r WITH (NOLOCK)
                    LEFT JOIN (
                        SELECT kode, MAX(kategori) AS kategori
                        FROM DB_ONE.dbo.tbl_m_roster_keterangan WITH (NOLOCK)
                        GROUP BY kode
                    ) k ON r.status = k.kode
                    WHERE r.working_date >= @startDate AND r.working_date <= @endDate
                      AND r.nik IS NOT NULL AND r.nik <> ''
                    ORDER BY r.nik, r.working_date;
                ";

                using var cmd = new SqlCommand(sql, conn);
                cmd.CommandTimeout = 45;
                cmd.Parameters.Add("@startDate", SqlDbType.Date).Value = startDate;
                cmd.Parameters.Add("@endDate", SqlDbType.Date).Value = endDate;

                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    string nik = reader.GetString(0).Trim();
                    DateTime wDate = reader.GetDateTime(1);
                    string status = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    string classifiedType = reader.IsDBNull(3) ? "OFF" : reader.GetString(3);

                    if (!result.TryGetValue(nik, out var summary))
                    {
                        summary = new IndeximRosterMonthSummary
                        {
                            Nik = nik,
                            Year = year,
                            Month = month,
                            TotalDaysInMonth = daysInMonth,
                            WorkDays = 0,
                            OffDays = 0,
                            HasOneRoster = true
                        };
                        result[nik] = summary;
                    }

                    if (classifiedType == "WORK")
                    {
                        summary.WorkDays++;
                    }
                    else
                    {
                        summary.OffDays++;
                    }

                    summary.DailyStatuses[wDate.Date] = status;
                    summary.DailyCategories[wDate.Date] = classifiedType;
                }

                _cache.Set(cacheKey, result, TimeSpan.FromHours(4));
                _logger.LogInformation("IndeximRosterService: Loaded roster from DB_ONE for {Year}-{Month:D2} for {Count} employees.",
                    year, month, result.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "IndeximRosterService: Error querying DB_ONE.dbo.tbl_m_roster_detail for {Year}-{Month:D2}", year, month);
            }

            return result;
        }

        public async Task<IndeximRosterMonthSummary?> GetEmployeeIndeximRosterAsync(string nik, int year, int month)
        {
            if (string.IsNullOrWhiteSpace(nik)) return null;
            var summaries = await GetIndeximRosterSummariesAsync(year, month);
            if (summaries.TryGetValue(nik.Trim(), out var summary))
            {
                return summary;
            }
            return null;
        }

        /// <summary>
        /// Menghitung rentang tanggal Dinas (Onsite) & Cuti Roster (Offsite) dari DB_ONE
        /// dalam jendela +/- 60 hari sekitar referenceDate agar tampilan Dinas/Cuti di MBS
        /// selalu akurat mengikuti OneDB (termasuk periode lintas bulan).
        /// </summary>
        public async Task<Dictionary<string, IndeximRosterCycleInfo>> GetIndeximRosterCyclesAsync(DateTime referenceDate)
        {
            var refDay = referenceDate.Date;
            var cacheKey = GetCycleCacheKey(refDay);
            if (_cache.TryGetValue(cacheKey, out Dictionary<string, IndeximRosterCycleInfo>? cached) && cached != null)
            {
                return cached;
            }

            var result = new Dictionary<string, IndeximRosterCycleInfo>(StringComparer.OrdinalIgnoreCase);
            var connStr = _configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrEmpty(connStr)) return result;

            var windowStart = refDay.AddDays(-60);
            var windowEnd = refDay.AddDays(60);

            try
            {
                using var conn = new SqlConnection(connStr);
                await conn.OpenAsync();

                const string sql = @"
                    SELECT r.nik, r.working_date, ISNULL(r.status, '') AS status, ISNULL(k.kategori, '') AS kategori
                    FROM DB_ONE.dbo.tbl_m_roster_detail r WITH (NOLOCK)
                    LEFT JOIN (
                        SELECT kode, MAX(kategori) AS kategori
                        FROM DB_ONE.dbo.tbl_m_roster_keterangan WITH (NOLOCK)
                        GROUP BY kode
                    ) k ON r.status = k.kode
                    WHERE r.working_date >= @windowStart AND r.working_date <= @windowEnd
                      AND r.nik IS NOT NULL AND r.nik <> ''
                    ORDER BY r.nik, r.working_date;
                ";

                var rawByNik = new Dictionary<string, List<(DateTime Date, string Status, string Kategori)>>(StringComparer.OrdinalIgnoreCase);
                using (var cmd = new SqlCommand(sql, conn))
                {
                    cmd.CommandTimeout = 45;
                    cmd.Parameters.Add("@windowStart", SqlDbType.Date).Value = windowStart;
                    cmd.Parameters.Add("@windowEnd", SqlDbType.Date).Value = windowEnd;

                    using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var nik = reader.GetString(0).Trim();
                        var dt = reader.GetDateTime(1).Date;
                        var st = reader.GetString(2).Trim();
                        var kat = reader.GetString(3).Trim();
                        if (!rawByNik.TryGetValue(nik, out var list))
                        {
                            list = new List<(DateTime, string, string)>();
                            rawByNik[nik] = list;
                        }
                        list.Add((dt, st, kat));
                    }
                }

                foreach (var kv in rawByNik)
                {
                    var days = kv.Value;
                    // Build contiguous runs of Cuti (status contains Roster/Cuti/Travel) vs Dinas
                    var runs = new List<(bool IsCuti, DateTime Start, DateTime End)>();
                    foreach (var d in days)
                    {
                        bool isCuti = d.Status.Contains("Roster", StringComparison.OrdinalIgnoreCase)
                            || d.Status.Contains("Cuti", StringComparison.OrdinalIgnoreCase)
                            || d.Status.Contains("Travel", StringComparison.OrdinalIgnoreCase);
                        if (runs.Count == 0 || runs[^1].IsCuti != isCuti || (d.Date - runs[^1].End).TotalDays > 1)
                        {
                            runs.Add((isCuti, d.Date, d.Date));
                        }
                        else
                        {
                            runs[^1] = (isCuti, runs[^1].Start, d.Date);
                        }
                    }

                    var dinasRuns = runs.Where(x => !x.IsCuti).ToList();
                    var cutiRuns = runs.Where(x => x.IsCuti).ToList();

                    (DateTime Start, DateTime End)? chosenDinas = null;
                    (DateTime Start, DateTime End)? chosenCuti = null;

                    var activeCuti = cutiRuns.FirstOrDefault(x => x.Start <= refDay && x.End >= refDay);
                    var activeDinas = dinasRuns.FirstOrDefault(x => x.Start <= refDay && x.End >= refDay);

                    if (activeCuti.Start != default)
                    {
                        chosenCuti = (activeCuti.Start, activeCuti.End);
                        var prevDinas = dinasRuns.LastOrDefault(x => x.End < activeCuti.Start);
                        if (prevDinas.Start != default) chosenDinas = (prevDinas.Start, prevDinas.End);
                    }
                    else if (activeDinas.Start != default)
                    {
                        chosenDinas = (activeDinas.Start, activeDinas.End);
                        var nextCuti = cutiRuns.FirstOrDefault(x => x.Start > activeDinas.End);
                        if (nextCuti.Start != default)
                        {
                            chosenCuti = (nextCuti.Start, nextCuti.End);
                        }
                        else
                        {
                            var prevCuti = cutiRuns.LastOrDefault(x => x.End < activeDinas.Start);
                            if (prevCuti.Start != default) chosenCuti = (prevCuti.Start, prevCuti.End);
                        }
                    }
                    else
                    {
                        if (dinasRuns.Count > 0) chosenDinas = (dinasRuns[^1].Start, dinasRuns[^1].End);
                        if (cutiRuns.Count > 0) chosenCuti = (cutiRuns[^1].Start, cutiRuns[^1].End);
                    }

                    result[kv.Key] = new IndeximRosterCycleInfo
                    {
                        Nik = kv.Key,
                        AwalDinas = chosenDinas?.Start,
                        AkhirDinas = chosenDinas?.End,
                        AwalCuti = chosenCuti?.Start,
                        AkhirCuti = chosenCuti?.End
                    };
                }

                _cache.Set(cacheKey, result, TimeSpan.FromHours(4));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "IndeximRosterService: Error computing roster cycles from DB_ONE.");
            }

            return result;
        }

        public async Task<IndeximRosterCycleInfo?> GetEmployeeIndeximRosterCycleAsync(string nik, DateTime referenceDate)
        {
            if (string.IsNullOrWhiteSpace(nik)) return null;
            var cycles = await GetIndeximRosterCyclesAsync(referenceDate);
            return cycles.TryGetValue(nik.Trim(), out var info) ? info : null;
        }
    }
}
