using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MBS_SAP.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MBS_SAP.Services
{
    public class EwsArgatechOptions
    {
        public bool Enabled { get; set; } = true;
        public string BaseUrl { get; set; } = "https://ews.argatech.com";
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; } = 12;
        public int CacheSeconds { get; set; } = 20;
    }

    public class EwsFetchResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<SlopeDeviceDto> Devices { get; set; } = new();
        public List<SlopeSensorRawDto> RawSensors { get; set; } = new();
        public List<SlopeAlertDto> Alerts { get; set; } = new();
        public List<SlopeHourlyTrendDto> HourlyTrends { get; set; } = new();
    }

    public class EwsArgatechService
    {
        private readonly EwsArgatechOptions _options;
        private readonly ILogger<EwsArgatechService> _logger;
        private readonly CookieContainer _cookies = new();
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _authLock = new(1, 1);

        private string _csrfToken = string.Empty;
        private bool _isAuthenticated;
        private DateTime _lastAuthAt = DateTime.MinValue;

        private sealed record KnownDevice(int DeviceId, string DeviceName, string SiteLocation);
        private sealed record KnownSensor(int SensorId, int DeviceId, int Slot, string SensorName, double? ThresholdAccumulative);

        private static readonly List<KnownDevice> DefaultDevices = new()
        {
            new(274, "EXT IC_ Shotcrete km17 Kosongan", "Shotcrete KM17"),
            new(275, "EXT IC T6 Extend", "T6 Extend"),
            new(276, "EXT IC_ Hauling Road KM 17 Muatan", "Hauling KM17"),
            new(497, "EXT IC 01_T4 KPP", "T4 KPP"),
            new(498, "EXT IC 02_WD9", "T4 WD9"),
            new(500, "EXT IC 03_Central", "Central"),
            new(502, "EXT IC 04_Jl Mawar", "JL Mawar")
        };

        private static readonly List<KnownSensor> DefaultSensors = new()
        {
            new(3753, 274, 1, "D1", 200),
            new(1370, 274, 2, "D2_Tertimbun Di T4KPP", 150),
            new(3754, 274, 3, "D3", 200),
            new(1372, 275, 1, "D1- POSISI DI KONTAINER 33", 350),
            new(1373, 275, 2, "D2_LW_S35", 300),
            new(1374, 275, 3, "D3 - Kontainer 33", 350),
            new(1375, 276, 1, "D1 - Sensor hilang (Shotcrete km17)", 150),
            new(1376, 276, 2, "D2 - Hilang Di km17(diambil orang)", 150),
            new(1377, 276, 3, "D3 - HAULING KM15", null),
            new(2924, 497, 1, "D1_LW S27", null),
            new(2925, 497, 2, "D2_LW_S27", null),
            new(2926, 497, 3, "D3_ Kontainer 33", null),
            new(2956, 498, 1, "D1", null),
            new(2957, 498, 2, "D2", null),
            new(2958, 498, 3, "D3_Kontainer 33", null),
            new(2965, 500, 1, "D1", null),
            new(2966, 500, 2, "D2", null),
            new(2967, 500, 3, "D3", null),
            new(2982, 502, 1, "D1_JL MAWAR 5,5", null),
            new(2983, 502, 2, "D2_PE_HW", null),
            new(2984, 502, 3, "D3_PE_HW", null)
        };

        private static readonly Dictionary<string, int> IndonesianMonths = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Januari"] = 1, ["Februari"] = 2, ["Maret"] = 3, ["April"] = 4,
            ["Mei"] = 5, ["Juni"] = 6, ["Juli"] = 7, ["Agustus"] = 8,
            ["September"] = 9, ["Oktober"] = 10, ["November"] = 11, ["Desember"] = 12,
            ["Jan"] = 1, ["Feb"] = 2, ["Mar"] = 3, ["Apr"] = 4,
            ["Jun"] = 6, ["Jul"] = 7, ["Agu"] = 8, ["Ags"] = 8,
            ["Sep"] = 9, ["Okt"] = 10, ["Nov"] = 11, ["Des"] = 12
        };

        public EwsArgatechService(IOptions<EwsArgatechOptions> options, ILogger<EwsArgatechService> logger)
        {
            _options = options.Value;
            _logger = logger;

            var handler = new HttpClientHandler
            {
                CookieContainer = _cookies,
                UseCookies = true,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            _http = new HttpClient(handler)
            {
                BaseAddress = new Uri(_options.BaseUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(Math.Max(5, _options.TimeoutSeconds))
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) MBS-SAP-EWS-Sync/1.0");
        }

        public bool IsConfigured =>
            _options.Enabled &&
            !string.IsNullOrWhiteSpace(_options.Username) &&
            !string.IsNullOrWhiteSpace(_options.Password);

        public async Task<EwsFetchResult> FetchLiveDataAsync(
            Func<string, string, string, SlopeSensorCoordDto?> coordMatcher,
            double criticalThresholdMm = 200.0)
        {
            if (!_options.Enabled)
            {
                return new EwsFetchResult { Success = false, Message = "EwsArgatech dinonaktifkan di konfigurasi." };
            }

            if (!IsConfigured)
            {
                return new EwsFetchResult
                {
                    Success = false,
                    Message = "Kredensial EwsArgatech (Username/Password) belum diisi di appsettings.json."
                };
            }

            try
            {
                if (!await EnsureAuthenticatedAsync(forceRelogin: false))
                {
                    return new EwsFetchResult
                    {
                        Success = false,
                        Message = "Gagal login ke https://ews.argatech.com/site/login. Periksa Username/Password di appsettings.json."
                    };
                }

                var deviceTasks = DefaultDevices.Select(d => FetchDeviceBundleAsync(d, coordMatcher, criticalThresholdMm)).ToList();
                var bundles = await Task.WhenAll(deviceTasks);

                // Jika semua gagal karena sesi habis, coba re-login sekali lagi
                if (bundles.All(b => !b.Ok && b.NeedsReauth))
                {
                    if (await EnsureAuthenticatedAsync(forceRelogin: true))
                    {
                        deviceTasks = DefaultDevices.Select(d => FetchDeviceBundleAsync(d, coordMatcher, criticalThresholdMm)).ToList();
                        bundles = await Task.WhenAll(deviceTasks);
                    }
                }

                var devices = new List<SlopeDeviceDto>();
                var rawSensors = new List<SlopeSensorRawDto>();
                var alerts = new List<SlopeAlertDto>();
                var hourlyTrends = new List<SlopeHourlyTrendDto>();

                long alertIdSeq = 1;
                foreach (var b in bundles)
                {
                    if (b.Device == null) continue;
                    devices.Add(b.Device);
                    rawSensors.AddRange(b.RawSensors);
                    hourlyTrends.AddRange(b.HourlyTrends);
                    foreach (var a in b.Alerts)
                    {
                        a.AlertId = alertIdSeq++;
                        alerts.Add(a);
                    }
                }

                if (devices.Count == 0)
                {
                    return new EwsFetchResult
                    {
                        Success = false,
                        Message = "Tidak ada data device yang berhasil diambil dari ews.argatech.com."
                    };
                }

                // Urutkan device: CRITICAL -> WARNING -> NORMAL, lalu DeviceId
                devices = devices
                    .OrderBy(d => d.Status == "CRITICAL" ? 1 : (d.Status == "WARNING" ? 2 : 3))
                    .ThenBy(d => d.DeviceId)
                    .ToList();

                return new EwsFetchResult
                {
                    Success = true,
                    Message = $"Sinkronisasi live berhasil ({devices.Count} device, {rawSensors.Count} sensor).",
                    Devices = devices,
                    RawSensors = rawSensors,
                    Alerts = alerts.OrderByDescending(a => a.ReadingTs).Take(15).ToList(),
                    HourlyTrends = hourlyTrends.OrderBy(h => h.HourStr).ThenBy(h => h.DeviceId).ToList()
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saat mengambil data live dari EWS Argatech");
                return new EwsFetchResult
                {
                    Success = false,
                    Message = $"Gagal mengakses ews.argatech.com: {ex.Message}"
                };
            }
        }

        private async Task<bool> EnsureAuthenticatedAsync(bool forceRelogin)
        {
            if (!forceRelogin && _isAuthenticated && (DateTime.UtcNow - _lastAuthAt).TotalMinutes < 25)
                return true;

            await _authLock.WaitAsync();
            try
            {
                if (!forceRelogin && _isAuthenticated && (DateTime.UtcNow - _lastAuthAt).TotalMinutes < 25)
                    return true;

                // 1. GET /site/login untuk mengambil CSRF token
                var loginGet = await _http.GetAsync("site/login");
                var loginHtml = await loginGet.Content.ReadAsStringAsync();

                // Jika sudah redirect ke dashboard (cookie masih aktif)
                if (loginGet.RequestMessage?.RequestUri?.AbsolutePath.Contains("/site/login", StringComparison.OrdinalIgnoreCase) == false &&
                    !loginHtml.Contains("LoginForm[username]", StringComparison.OrdinalIgnoreCase))
                {
                    _csrfToken = ExtractCsrfToken(loginHtml) ?? _csrfToken;
                    _isAuthenticated = true;
                    _lastAuthAt = DateTime.UtcNow;
                    return true;
                }

                string csrf = ExtractCsrfToken(loginHtml) ?? string.Empty;

                // 2. POST /site/login
                var form = new Dictionary<string, string>
                {
                    ["_csrf"] = csrf,
                    ["LoginForm[username]"] = _options.Username,
                    ["LoginForm[password]"] = _options.Password,
                    ["LoginForm[rememberMe]"] = "1"
                };

                var postRes = await _http.PostAsync("site/login", new FormUrlEncodedContent(form));
                var postHtml = await postRes.Content.ReadAsStringAsync();

                bool stillOnLogin =
                    (postRes.RequestMessage?.RequestUri?.AbsolutePath.Contains("/site/login", StringComparison.OrdinalIgnoreCase) == true) ||
                    postHtml.Contains("LoginForm[username]", StringComparison.OrdinalIgnoreCase);

                if (stillOnLogin)
                {
                    _isAuthenticated = false;
                    _logger.LogWarning("Login ke ews.argatech.com gagal (masih di halaman login).");
                    return false;
                }

                _csrfToken = ExtractCsrfToken(postHtml) ?? csrf;
                _isAuthenticated = true;
                _lastAuthAt = DateTime.UtcNow;
                return true;
            }
            finally
            {
                _authLock.Release();
            }
        }

        private sealed class DeviceBundle
        {
            public bool Ok { get; set; }
            public bool NeedsReauth { get; set; }
            public SlopeDeviceDto? Device { get; set; }
            public List<SlopeSensorRawDto> RawSensors { get; set; } = new();
            public List<SlopeAlertDto> Alerts { get; set; } = new();
            public List<SlopeHourlyTrendDto> HourlyTrends { get; set; } = new();
        }

        private async Task<DeviceBundle> FetchDeviceBundleAsync(
            KnownDevice dev,
            Func<string, string, string, SlopeSensorCoordDto?> coordMatcher,
            double criticalThresholdMm)
        {
            var bundle = new DeviceBundle();
            try
            {
                // 1. Ambil 50 titik terbaru (1-menitan) untuk nilai terkini
                var latestJson = await PostDataApiAsync($"dashboard/data-api/data?renderTo=geovos_displacement&device={dev.DeviceId}&limit=50&legend=1&marker=auto&interval=undefined&processing=undefined");
                if (latestJson == null)
                {
                    bundle.NeedsReauth = true;
                    return bundle;
                }

                using var doc = JsonDocument.Parse(latestJson);
                var root = doc.RootElement;

                string statusRaw = root.TryGetProperty("status", out var pStatus) ? (pStatus.GetString() ?? "off") : "off";
                bool isOnline = statusRaw.Equals("on", StringComparison.OrdinalIgnoreCase);
                string lastConnectRaw = root.TryGetProperty("lastConnect", out var pConn) ? (pConn.GetString() ?? "") : "";
                string lastTimeRaw = root.TryGetProperty("lastTime", out var pTime) ? (pTime.GetString() ?? "") : "";

                DateTime? parsedLastTs = ParseEwsTimestamp(lastTimeRaw) ?? ParseEwsTimestamp(lastConnectRaw);
                string latestTsFormatted = parsedLastTs.HasValue
                    ? parsedLastTs.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    : string.Empty;

                // Waktu sekarang di WITA (UTC+8)
                DateTime nowWita = DateTime.UtcNow.AddHours(8);
                int? minsAgo = parsedLastTs.HasValue
                    ? Math.Max(0, (int)Math.Round((nowWita - parsedLastTs.Value).TotalMinutes))
                    : null;

                bool alarmFlag = root.TryGetProperty("alarm", out var pAlarm) && pAlarm.ValueKind == JsonValueKind.True;

                var categories = new List<DateTime?>();
                if (root.TryGetProperty("categories", out var pCats) && pCats.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in pCats.EnumerateArray())
                    {
                        categories.Add(ParseEwsTimestamp(c.GetString()));
                    }
                }

                var knownSensorsForDev = DefaultSensors.Where(s => s.DeviceId == dev.DeviceId).ToList();
                var devDto = new SlopeDeviceDto
                {
                    DeviceId = dev.DeviceId,
                    DeviceCode = $"EXT_{dev.DeviceId}",
                    DeviceName = dev.DeviceName,
                    SiteLocation = isOnline ? $"{dev.SiteLocation} • ONLINE" : $"{dev.SiteLocation} • OFFLINE",
                    Status = "NORMAL",
                    LastReadingTs = latestTsFormatted,
                    Sensors = new List<SlopeSensorItemDto>()
                };

                if (root.TryGetProperty("series", out var pSeries) && pSeries.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var sElem in pSeries.EnumerateArray())
                    {
                        idx++;
                        string sName = sElem.TryGetProperty("name", out var pSName) ? (pSName.GetString() ?? $"Sensor {idx}") : $"Sensor {idx}";
                        string uSuffix = "mm";
                        if (sElem.TryGetProperty("tooltip", out var pTip) && pTip.TryGetProperty("valueSuffix", out var pSuf))
                        {
                            var suf = (pSuf.GetString() ?? "mm").Trim();
                            if (!string.IsNullOrEmpty(suf)) uSuffix = suf;
                        }

                        var values = new List<(int index, double val)>();
                        if (sElem.TryGetProperty("data", out var pData) && pData.ValueKind == JsonValueKind.Array)
                        {
                            int ptIdx = 0;
                            foreach (var pt in pData.EnumerateArray())
                            {
                                if (pt.ValueKind == JsonValueKind.Number && pt.TryGetDouble(out double v))
                                {
                                    values.Add((ptIdx, v));
                                }
                                else if (pt.ValueKind == JsonValueKind.Object && pt.TryGetProperty("y", out var py) && py.TryGetDouble(out double vy))
                                {
                                    values.Add((ptIdx, vy));
                                }
                                ptIdx++;
                            }
                        }

                        double latestVal = values.Count > 0 ? values[^1].val : 0.0;
                        double prevVal = values.Count > 1 ? values[^2].val : latestVal;
                        double deltaVal = Math.Round(latestVal - prevVal, 2);

                        // Hitung velocity per jam dari rentang series
                        double velPerHour = 0.0;
                        if (values.Count >= 2)
                        {
                            var firstPt = values[0];
                            var lastPt = values[^1];
                            DateTime? t0 = firstPt.index < categories.Count ? categories[firstPt.index] : null;
                            DateTime? t1 = lastPt.index < categories.Count ? categories[lastPt.index] : null;
                            if (t0.HasValue && t1.HasValue && (t1.Value - t0.Value).TotalHours > 0.01)
                            {
                                velPerHour = Math.Round((lastPt.val - firstPt.val) / (t1.Value - t0.Value).TotalHours, 3);
                            }
                        }

                        // Timestamp titik data terakhir sensor
                        string sensorTs = latestTsFormatted;
                        if (values.Count > 0)
                        {
                            int lastPtIdx = values[^1].index;
                            if (lastPtIdx < categories.Count && categories[lastPtIdx].HasValue)
                            {
                                sensorTs = categories[lastPtIdx]!.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                            }
                        }

                        var known = knownSensorsForDev.FirstOrDefault(k =>
                            k.SensorName.Equals(sName, StringComparison.OrdinalIgnoreCase))
                            ?? (idx - 1 < knownSensorsForDev.Count ? knownSensorsForDev[idx - 1] : null);

                        int sensorId = known?.SensorId ?? (dev.DeviceId * 10 + idx);
                        int slot = known?.Slot ?? idx;
                        double thresholdAcc = known?.ThresholdAccumulative ?? criticalThresholdMm;

                        string alertStatus = "NORMAL";
                        if (alarmFlag || Math.Abs(latestVal) > criticalThresholdMm || Math.Abs(latestVal) > thresholdAcc)
                        {
                            alertStatus = "CRITICAL";
                        }
                        else if (Math.Abs(latestVal) >= thresholdAcc * 0.8)
                        {
                            alertStatus = "WARNING";
                        }

                        if (alertStatus == "CRITICAL") devDto.Status = "CRITICAL";
                        else if (alertStatus == "WARNING" && devDto.Status != "CRITICAL") devDto.Status = "WARNING";

                        var coord = coordMatcher(dev.DeviceName, sName, $"S_D{slot}");

                        devDto.Sensors.Add(new SlopeSensorItemDto
                        {
                            SensorId = sensorId,
                            SensorSlot = slot,
                            SensorCode = $"S_D{slot}",
                            SensorName = sName,
                            SensorTypeName = "Displacement",
                            UnitSuffix = uSuffix,
                            LocationDesc = dev.SiteLocation,
                            BaselineValue = 0.0,
                            LatestValue = latestVal,
                            DeltaValue = deltaVal,
                            AccumulativeDisplacement = latestVal,
                            LateralDisplacement = latestVal,
                            VelocityPerHour = velPerHour,
                            VelocityPerDay = Math.Round(velPerHour * 24.0, 2),
                            ThresholdAccumulative = thresholdAcc,
                            AlertStatus = alertStatus,
                            LatestTs = sensorTs,
                            MinutesSinceLastReading = minsAgo,
                            UniqueId = coord?.UniqueId ?? string.Empty,
                            ExtensoId = coord?.ExtensoId ?? string.Empty,
                            Area = coord?.Area ?? string.Empty,
                            LocationCoord = coord?.Location ?? string.Empty,
                            CoordinateN = coord?.N,
                            CoordinateE = coord?.E
                        });

                        bundle.RawSensors.Add(new SlopeSensorRawDto
                        {
                            SensorId = sensorId,
                            AlertStatus = alertStatus,
                            LatestTs = sensorTs,
                            MinutesSinceLastReading = minsAgo,
                            LatestValue = latestVal,
                            VelocityPerHour = velPerHour,
                            SensorName = sName,
                            DeviceName = dev.DeviceName
                        });

                        if (alertStatus == "CRITICAL" || alertStatus == "WARNING")
                        {
                            bundle.Alerts.Add(new SlopeAlertDto
                            {
                                DeviceName = dev.DeviceName,
                                SiteLocation = dev.SiteLocation,
                                SensorName = sName,
                                AlertLevel = alertStatus,
                                MetricType = "Displacement",
                                MeasuredValue = latestVal,
                                ThresholdValue = thresholdAcc,
                                AlertMessage = $"EWS Argatech: {sName} terukur {latestVal:0.##} mm (batas {thresholdAcc:0.##} mm)",
                                ReadingTs = sensorTs
                            });
                        }
                    }
                }

                if (!isOnline)
                {
                    bundle.Alerts.Add(new SlopeAlertDto
                    {
                        DeviceName = dev.DeviceName,
                        SiteLocation = dev.SiteLocation,
                        SensorName = "Gateway",
                        AlertLevel = "WARNING",
                        MetricType = "Connectivity",
                        MeasuredValue = minsAgo ?? 0,
                        ThresholdValue = 60,
                        AlertMessage = $"Unit {dev.DeviceName} OFFLINE sejak {latestTsFormatted} WITA",
                        ReadingTs = latestTsFormatted
                    });
                }

                // 2. Ambil data hourly untuk grafik tren 24 jam
                if (isOnline)
                {
                    var hourlyJson = await PostDataApiAsync($"dashboard/data-api/data?renderTo=geovos_displacement&device={dev.DeviceId}&limit=24&legend=1&marker=auto&interval=hourly&processing=undefined");
                    if (hourlyJson != null)
                    {
                        using var hDoc = JsonDocument.Parse(hourlyJson);
                        var hRoot = hDoc.RootElement;
                        var hCats = new List<DateTime?>();
                        if (hRoot.TryGetProperty("categories", out var phCats) && phCats.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in phCats.EnumerateArray())
                            {
                                hCats.Add(ParseEwsTimestamp(c.GetString()));
                            }
                        }

                        if (hRoot.TryGetProperty("series", out var phSeries) && phSeries.ValueKind == JsonValueKind.Array)
                        {
                            int sIdx = 0;
                            foreach (var hs in phSeries.EnumerateArray())
                            {
                                sIdx++;
                                string hsName = hs.TryGetProperty("name", out var pHSN) ? (pHSN.GetString() ?? $"S{sIdx}") : $"S{sIdx}";
                                if (hs.TryGetProperty("data", out var phData) && phData.ValueKind == JsonValueKind.Array)
                                {
                                    int ptIdx = 0;
                                    foreach (var pt in phData.EnumerateArray())
                                    {
                                        if (ptIdx < hCats.Count && hCats[ptIdx].HasValue)
                                        {
                                            double? v = null;
                                            if (pt.ValueKind == JsonValueKind.Number && pt.TryGetDouble(out double dv)) v = dv;
                                            else if (pt.ValueKind == JsonValueKind.Object && pt.TryGetProperty("y", out var py) && py.TryGetDouble(out double yv)) v = yv;

                                            if (v.HasValue)
                                            {
                                                bundle.HourlyTrends.Add(new SlopeHourlyTrendDto
                                                {
                                                    DeviceId = dev.DeviceId,
                                                    DeviceName = dev.DeviceName,
                                                    SensorId = dev.DeviceId * 10 + sIdx,
                                                    SensorName = hsName,
                                                    UnitSuffix = "mm",
                                                    HourStr = hCats[ptIdx]!.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                                                    AvgAccumulative = v.Value,
                                                    MaxVelocity = 0.0
                                                });
                                            }
                                        }
                                        ptIdx++;
                                    }
                                }
                            }
                        }
                    }
                }

                bundle.Ok = true;
                bundle.Device = devDto;
                return bundle;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal mengambil data device {DeviceId} dari EWS Argatech", dev.DeviceId);
                return bundle;
            }
        }

        private const string DefaultSlotsJson = "[{\"key\":\"value\",\"slot\":\"1\"},{\"key\":\"value\",\"slot\":\"2\"},{\"key\":\"value\",\"slot\":\"3\"}]";

        private async Task<string?> PostDataApiAsync(string relativeUrl)
        {
            var formParams = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("slots", DefaultSlotsJson)
            };
            if (!string.IsNullOrEmpty(_csrfToken))
            {
                formParams.Add(new KeyValuePair<string, string>("_csrf", _csrfToken));
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, relativeUrl)
            {
                Content = new FormUrlEncodedContent(formParams)
            };
            req.Headers.Add("X-Requested-With", "XMLHttpRequest");
            if (!string.IsNullOrEmpty(_csrfToken))
            {
                req.Headers.Add("X-CSRF-Token", _csrfToken);
            }

            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode) return null;

            var body = await res.Content.ReadAsStringAsync();
            var trimmed = body.TrimStart();
            if (!trimmed.StartsWith("{") && !trimmed.StartsWith("["))
            {
                // Kemungkinan diarahkan ke halaman login HTML
                return null;
            }
            return body;
        }

        public async Task<(bool Success, int DevicesSynced, int ReadingsInserted, string Message)> SyncToDbXtensAsync(
            string xtensConnectionString,
            double criticalThresholdMm = 200.0)
        {
            if (!IsConfigured || string.IsNullOrWhiteSpace(xtensConnectionString))
            {
                return (false, 0, 0, "EwsArgatech atau XtensConnection belum dikonfigurasi.");
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var live = await FetchLiveDataAsync((_, _, _) => null, criticalThresholdMm);
            if (!live.Success || live.Devices.Count == 0)
            {
                return (false, 0, 0, live.Message);
            }

            int devicesSynced = 0;
            int readingsInserted = 0;
            var nowWita = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));

            using var conn = new SqlConnection(xtensConnectionString);
            await conn.OpenAsync();

            foreach (var dev in live.Devices)
            {
                DateTimeOffset? devLastTs = null;
                if (DateTime.TryParse(dev.LastReadingTs, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDevDt))
                {
                    devLastTs = new DateTimeOffset(DateTime.SpecifyKind(parsedDevDt, DateTimeKind.Unspecified), TimeSpan.FromHours(8));
                }

                var cleanSite = (dev.SiteLocation ?? string.Empty)
                    .Replace(" • ONLINE", "", StringComparison.OrdinalIgnoreCase)
                    .Replace(" • OFFLINE", "", StringComparison.OrdinalIgnoreCase)
                    .Trim();

                // 1. Upsert tbl_m_device
                const string upsertDeviceSql = @"
                    IF EXISTS (SELECT 1 FROM dbo.tbl_m_device WHERE device_id = @devId)
                    BEGIN
                        UPDATE dbo.tbl_m_device
                        SET device_name = @devName,
                            site_location = @siteLoc,
                            last_seen_at = @nowWita,
                            last_synced_at = @nowWita,
                            last_reading_ts = COALESCE(@lastTs, last_reading_ts),
                            is_active = 1,
                            updated_at = @nowWita
                        WHERE device_id = @devId;
                    END
                    ELSE
                    BEGIN
                        INSERT INTO dbo.tbl_m_device (device_id, device_code, device_name, site_location, last_seen_at, last_synced_at, last_reading_ts, is_active, created_at, updated_at)
                        VALUES (@devId, @devCode, @devName, @siteLoc, @nowWita, @nowWita, @lastTs, 1, @nowWita, @nowWita);
                    END";

                using (var cmdDev = new SqlCommand(upsertDeviceSql, conn))
                {
                    cmdDev.Parameters.Add("@devId", SqlDbType.Int).Value = dev.DeviceId;
                    cmdDev.Parameters.Add("@devCode", SqlDbType.NVarChar, 50).Value = $"EXT-{dev.DeviceId}";
                    cmdDev.Parameters.Add("@devName", SqlDbType.NVarChar, 200).Value = dev.DeviceName;
                    cmdDev.Parameters.Add("@siteLoc", SqlDbType.NVarChar, 200).Value = cleanSite;
                    cmdDev.Parameters.Add("@nowWita", SqlDbType.DateTimeOffset).Value = nowWita;
                    cmdDev.Parameters.Add("@lastTs", SqlDbType.DateTimeOffset).Value = (object?)devLastTs ?? DBNull.Value;
                    await cmdDev.ExecuteNonQueryAsync();
                }

                int devReadingsInserted = 0;
                foreach (var s in dev.Sensors)
                {
                    if (s.SensorId <= 0) continue;

                    // 2. Upsert tbl_m_sensor
                    const string upsertSensorSql = @"
                        IF EXISTS (SELECT 1 FROM dbo.tbl_m_sensor WHERE sensor_id = @sId)
                        BEGIN
                            UPDATE dbo.tbl_m_sensor
                            SET sensor_code = @sCode,
                                sensor_name = @sName,
                                enable_status = 1,
                                disable_view = 0,
                                updated_at = @nowWita
                            WHERE sensor_id = @sId;
                        END
                        ELSE
                        BEGIN
                            INSERT INTO dbo.tbl_m_sensor (sensor_id, sensor_code, sensor_name, sensor_type_id, enable_status, disable_view, created_at, updated_at)
                            VALUES (@sId, @sCode, @sName, 1, 1, 0, @nowWita, @nowWita);
                        END";

                    using (var cmdSen = new SqlCommand(upsertSensorSql, conn))
                    {
                        cmdSen.Parameters.Add("@sId", SqlDbType.Int).Value = s.SensorId;
                        cmdSen.Parameters.Add("@sCode", SqlDbType.NVarChar, 50).Value = string.IsNullOrEmpty(s.SensorCode) ? $"D{s.SensorSlot}" : s.SensorCode;
                        cmdSen.Parameters.Add("@sName", SqlDbType.NVarChar, 200).Value = s.SensorName;
                        cmdSen.Parameters.Add("@nowWita", SqlDbType.DateTimeOffset).Value = nowWita;
                        await cmdSen.ExecuteNonQueryAsync();
                    }

                    // 3. Reconcile tbl_r_device_sensor slot mapping (retire old sensors replaced on Argatech)
                    const string syncLinkSql = @"
                        UPDATE dbo.tbl_r_device_sensor
                        SET is_current = 0, unassigned_at = @nowWita
                        WHERE device_id = @devId AND sensor_slot = @slot AND sensor_id <> @sId AND is_current = 1;

                        IF NOT EXISTS (SELECT 1 FROM dbo.tbl_r_device_sensor WHERE device_id = @devId AND sensor_id = @sId AND is_current = 1)
                        BEGIN
                            INSERT INTO dbo.tbl_r_device_sensor (device_id, sensor_id, sensor_slot, is_current, assigned_at)
                            VALUES (@devId, @sId, @slot, 1, @nowWita);
                        END";

                    using (var cmdLink = new SqlCommand(syncLinkSql, conn))
                    {
                        cmdLink.Parameters.Add("@devId", SqlDbType.Int).Value = dev.DeviceId;
                        cmdLink.Parameters.Add("@sId", SqlDbType.Int).Value = s.SensorId;
                        cmdLink.Parameters.Add("@slot", SqlDbType.Int).Value = s.SensorSlot;
                        cmdLink.Parameters.Add("@nowWita", SqlDbType.DateTimeOffset).Value = nowWita;
                        await cmdLink.ExecuteNonQueryAsync();
                    }

                    // 4. Insert reading if not already recorded for (sensor_id, reading_timestamp)
                    DateTimeOffset readingTs = nowWita;
                    if (DateTime.TryParse(s.LatestTs, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedSenDt))
                    {
                        readingTs = new DateTimeOffset(DateTime.SpecifyKind(parsedSenDt, DateTimeKind.Unspecified), TimeSpan.FromHours(8));
                    }

                    const string insertReadingSql = @"
                        IF NOT EXISTS (SELECT 1 FROM dbo.tbl_t_sensor_reading WHERE sensor_id = @sId AND reading_timestamp = @rTs)
                        BEGIN
                            INSERT INTO dbo.tbl_t_sensor_reading
                                (device_id, sensor_id, reading_timestamp, raw_value, delta_value, accumulative_displacement, lateral_displacement_mm, velocity_per_hour, velocity_per_day, alert_status, ingested_at)
                            VALUES
                                (@devId, @sId, @rTs, @rawVal, @deltaVal, @accumDisp, @latDisp, @velHr, @velDay, @alertStatus, @nowWita);
                            SELECT 1;
                        END
                        ELSE
                        BEGIN
                            SELECT 0;
                        END";

                    using (var cmdRead = new SqlCommand(insertReadingSql, conn))
                    {
                        cmdRead.Parameters.Add("@devId", SqlDbType.Int).Value = dev.DeviceId;
                        cmdRead.Parameters.Add("@sId", SqlDbType.Int).Value = s.SensorId;
                        cmdRead.Parameters.Add("@rTs", SqlDbType.DateTimeOffset).Value = readingTs;
                        cmdRead.Parameters.Add("@rawVal", SqlDbType.Decimal).Value = Convert.ToDecimal(Math.Round(s.LatestValue, 4));
                        cmdRead.Parameters.Add("@deltaVal", SqlDbType.Decimal).Value = Convert.ToDecimal(Math.Round(s.DeltaValue, 4));
                        cmdRead.Parameters.Add("@accumDisp", SqlDbType.Decimal).Value = Convert.ToDecimal(Math.Round(s.AccumulativeDisplacement, 4));
                        cmdRead.Parameters.Add("@latDisp", SqlDbType.Decimal).Value = Convert.ToDecimal(Math.Round(s.LateralDisplacement, 4));
                        cmdRead.Parameters.Add("@velHr", SqlDbType.Decimal).Value = Convert.ToDecimal(Math.Round(s.VelocityPerHour, 4));
                        cmdRead.Parameters.Add("@velDay", SqlDbType.Decimal).Value = Convert.ToDecimal(Math.Round(s.VelocityPerDay, 4));
                        cmdRead.Parameters.Add("@alertStatus", SqlDbType.VarChar, 20).Value = s.AlertStatus;
                        cmdRead.Parameters.Add("@nowWita", SqlDbType.DateTimeOffset).Value = nowWita;
                        var insertedObj = await cmdRead.ExecuteScalarAsync();
                        if (insertedObj != null && Convert.ToInt32(insertedObj) == 1)
                        {
                            devReadingsInserted++;
                            readingsInserted++;
                        }
                    }
                }

                // 5. Audit log to tbl_t_api_sync_log
                const string logSql = @"
                    INSERT INTO dbo.tbl_t_api_sync_log (device_id, param_limit, http_status_code, sensors_processed, readings_inserted, is_success, duration_ms, executed_at)
                    VALUES (@devId, 50, 200, @sCount, @rIns, 1, @durMs, @nowWita);";
                using (var cmdLog = new SqlCommand(logSql, conn))
                {
                    cmdLog.Parameters.Add("@devId", SqlDbType.Int).Value = dev.DeviceId;
                    cmdLog.Parameters.Add("@sCount", SqlDbType.Int).Value = dev.Sensors.Count;
                    cmdLog.Parameters.Add("@rIns", SqlDbType.Int).Value = devReadingsInserted;
                    cmdLog.Parameters.Add("@durMs", SqlDbType.Int).Value = (int)sw.ElapsedMilliseconds;
                    cmdLog.Parameters.Add("@nowWita", SqlDbType.DateTimeOffset).Value = nowWita;
                    await cmdLog.ExecuteNonQueryAsync();
                }

                devicesSynced++;
            }

            return (true, devicesSynced, readingsInserted, $"Synced {devicesSynced} devices, inserted {readingsInserted} new readings to DB_Xtens.");
        }

        private static string? ExtractCsrfToken(string html)
        {
            if (string.IsNullOrEmpty(html)) return null;

            var mInput = Regex.Match(html, @"name=""_csrf""\s+value=""([^""]+)""", RegexOptions.IgnoreCase);
            if (mInput.Success) return mInput.Groups[1].Value;

            var mMeta = Regex.Match(html, @"name=""csrf-token""\s+content=""([^""]+)""", RegexOptions.IgnoreCase);
            if (mMeta.Success) return mMeta.Groups[1].Value;

            return null;
        }

        private static DateTime? ParseEwsTimestamp(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim();

            // Format ISO: "2026-12-28 14:20:00+08" atau "2026-12-28 14:20:00"
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            {
                return dto.ToOffset(TimeSpan.FromHours(8)).DateTime;
            }
            if (DateTime.TryParseExact(s, new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var dtIso))
            {
                return dtIso;
            }

            // Format Indonesia: "28 Desember 2026 14.21.24" atau "28 Desember 2026 14:20:00"
            var m = Regex.Match(s, @"^(\d{1,2})\s+([A-Za-z]+)\s+(\d{4})(?:\s+(\d{1,2})[:.](\d{2})(?:[:.](\d{2}))?)?$");
            if (m.Success)
            {
                int day = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                string monthName = m.Groups[2].Value;
                int year = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                if (IndonesianMonths.TryGetValue(monthName, out int month))
                {
                    int hour = m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
                    int min = m.Groups[5].Success ? int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) : 0;
                    int sec = m.Groups[6].Success ? int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture) : 0;
                    try
                    {
                        return new DateTime(year, month, day, hour, min, sec);
                    }
                    catch { }
                }
            }

            return null;
        }
    }
}
