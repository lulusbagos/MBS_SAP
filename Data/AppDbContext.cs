using Microsoft.EntityFrameworkCore;
using MBS_SAP.Models;

namespace MBS_SAP.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
        {
        }

        public DbSet<PasswordOverride> PasswordOverrides { get; set; } = null!;
        public DbSet<HazardReport> HazardReports { get; set; } = null!;
        public DbSet<Inspection> Inspections { get; set; } = null!;
        public DbSet<ActionPlan> ActionPlans { get; set; } = null!;
        public DbSet<SafetyTalk> SafetyTalks { get; set; } = null!;
        public DbSet<P5m> P5ms { get; set; } = null!;
        public DbSet<TimelineLike> TimelineLikes { get; set; } = null!;
        public DbSet<TimelineComment> TimelineComments { get; set; } = null!;
        public DbSet<Notification> Notifications { get; set; } = null!;
        public DbSet<RunningText> RunningTexts { get; set; } = null!;
        public DbSet<AppUser> AppUsers { get; set; } = null!;
        public DbSet<MasterArea> MasterAreas { get; set; } = null!;
        public DbSet<AreaPjaRelation> AreaPjaRelations { get; set; } = null!;
        public DbSet<MasterBenchmark> Benchmarks { get; set; } = null!;
        public DbSet<Quiz> Quizzes { get; set; } = null!;
        public DbSet<QuizAnswer> QuizAnswers { get; set; } = null!;
        public DbSet<Observation> Observations { get; set; } = null!;
        public DbSet<P2hVehicle> P2hVehicles { get; set; } = null!;
        public DbSet<P2hReport> P2hReports { get; set; } = null!;
        public DbSet<DpaReport> DpaReports { get; set; } = null!;
        public DbSet<DpaDriver> DpaDrivers { get; set; } = null!;
        public DbSet<IncidentNews> IncidentNewsList { get; set; } = null!;
        public DbSet<AttendanceEvent> AttendanceEvents { get; set; } = null!;
        public DbSet<AttendanceRecord> AttendanceRecords { get; set; } = null!;
        public DbSet<UserScanPermission> UserScanPermissions { get; set; } = null!;
        public DbSet<Coaching> Coachings { get; set; } = null!;
        public DbSet<CoachingParticipant> CoachingParticipants { get; set; } = null!;
        public DbSet<Roster> Rosters { get; set; } = null!;
        public DbSet<MitraRosterView> MitraRosters { get; set; } = null!;
        public DbSet<MitraDepartmentDropdownView> MitraDepartmentDropdowns { get; set; } = null!;
        public DbSet<SapQualityAssessment> SapQualityAssessments { get; set; } = null!;

        // BBS (Behavior Based Safety)
        public DbSet<BbsCategory> BbsCategories { get; set; } = null!;
        public DbSet<BbsTopic> BbsTopics { get; set; } = null!;
        public DbSet<BbsBehavior> BbsBehaviors { get; set; } = null!;
        public DbSet<BbsObservation> BbsObservations { get; set; } = null!;
        public DbSet<BbsDocument> BbsDocuments { get; set; } = null!;
        public DbSet<BbsDocumentItem> BbsDocumentItems { get; set; } = null!;

        // FCI, RCI, DCI, SPI & GCI
        public DbSet<FciReport> FciReports { get; set; } = null!;
        public DbSet<RciReport> RciReports { get; set; } = null!;
        public DbSet<RciMember> RciMembers { get; set; } = null!;
        public DbSet<DciReport> DciReports { get; set; } = null!;
        public DbSet<SpiReport> SpiReports { get; set; } = null!;
        public DbSet<GciReport> GciReports { get; set; } = null!;

        // View entities
        public DbSet<KaryawanView> Karyawans { get; set; } = null!;
        public DbSet<PersonalView> Personals { get; set; } = null!;
        public DbSet<PenggunaView> Penggunas { get; set; } = null!;
        public DbSet<PerusahaanView> Perusahaans { get; set; } = null!;
        public DbSet<PerusahaanHierarchyRelationView> PerusahaanHierarchyRelations { get; set; } = null!;
        public DbSet<DepartemenView> Departemens { get; set; } = null!;
        public DbSet<JabatanView> Jabatans { get; set; } = null!;
        public DbSet<KaryawanJabatanMappingPreviewView> KaryawanJabatanMappings { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // Table mappings
            modelBuilder.Entity<PasswordOverride>()
                .ToTable("tbl_m_pengguna_sandi", tb => tb.UseSqlOutputClause(false))
                .HasKey(p => p.Nrp);

            modelBuilder.Entity<HazardReport>()
                .ToTable("tbl_t_hazard_report", tb => tb.UseSqlOutputClause(false));

            modelBuilder.Entity<Inspection>()
                .ToTable("tbl_t_inspection");

            modelBuilder.Entity<ActionPlan>()
                .ToTable("tbl_t_action_plan", tb => tb.UseSqlOutputClause(false));

            modelBuilder.Entity<SafetyTalk>()
                .ToTable("tbl_t_safety_talk");

            modelBuilder.Entity<P5m>()
                .ToTable("tbl_t_p5m");

            modelBuilder.Entity<Quiz>()
                .ToTable("table_m_quis");

            modelBuilder.Entity<QuizAnswer>()
                .ToTable("table_m_quis_detail");

            modelBuilder.Entity<Observation>()
                .ToTable("tbl_t_observation");

            modelBuilder.Entity<P2hVehicle>()
                .ToTable("tbl_m_p2h_vehicle");

            modelBuilder.Entity<P2hReport>()
                .ToTable("tbl_t_p2h_report");

            modelBuilder.Entity<DpaReport>()
                .ToTable("tbl_t_dpa_report");

            modelBuilder.Entity<DpaDriver>()
                .ToTable("tbl_m_dpa_driver");

            modelBuilder.Entity<DpaDriver>()
                .HasIndex(d => d.DriverNamaNormalized)
                .IsUnique();

            modelBuilder.Entity<TimelineLike>()
                .ToTable("tbl_t_likes");

            modelBuilder.Entity<TimelineComment>()
                .ToTable("tbl_t_comments");

            modelBuilder.Entity<RunningText>()
                .ToTable("tbl_m_running_text");

            modelBuilder.Entity<AppUser>(entity =>
            {
                entity.ToTable("tbl_t_app_user");
                entity.HasKey(e => e.Nik);
                entity.Property(e => e.Nik).HasColumnName("nik");
                entity.Property(e => e.Nama).HasColumnName("nama");
                entity.Property(e => e.Departemen).HasColumnName("departemen");
                entity.Property(e => e.Perusahaan).HasColumnName("perusahaan");
                entity.Property(e => e.IdPerusahaan).HasColumnName("id_perusahaan");
                entity.Property(e => e.KaryawanId).HasColumnName("karyawan_id");
                entity.Property(e => e.LastLogin).HasColumnName("last_login");
                entity.Property(e => e.Role).HasColumnName("role");
            });

            modelBuilder.Entity<MasterArea>(entity =>
            {
                entity.ToTable("tbl_m_area_utama");
                entity.HasMany(a => a.PjaList)
                      .WithOne(p => p.Area)
                      .HasForeignKey(p => p.AreaId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<AreaPjaRelation>(entity =>
            {
                entity.ToTable("tbl_r_area_pja");
                entity.HasIndex(e => new { e.AreaId, e.NikPja }).IsUnique();
            });

            modelBuilder.Entity<IncidentNews>(entity =>
            {
                entity.ToTable("tbl_t_incident_news");
                entity.Property(e => e.Id).HasColumnName("id");
                entity.Property(e => e.Judul).HasColumnName("judul");
                entity.Property(e => e.Konten).HasColumnName("konten");
                entity.Property(e => e.GambarUrl).HasColumnName("gambar_url");
                entity.Property(e => e.Lokasi).HasColumnName("lokasi");
                entity.Property(e => e.TanggalKejadian).HasColumnName("tanggal_kejadian");
                entity.Property(e => e.Kategori).HasColumnName("kategori");
                entity.Property(e => e.PerusahaanId).HasColumnName("perusahaan_id");
                entity.Property(e => e.DibuatOleh).HasColumnName("dibuat_oleh");
                entity.Property(e => e.NikPembuat).HasColumnName("nik_pembuat");
                entity.Property(e => e.IsPublished).HasColumnName("is_published");
                entity.Property(e => e.IsBanner).HasColumnName("is_banner");
                entity.Property(e => e.IsUpdate).HasColumnName("is_update");
                entity.Property(e => e.BannerUrutan).HasColumnName("banner_urutan");
                entity.Property(e => e.Tags).HasColumnName("tags");
                entity.Property(e => e.CreatedAt).HasColumnName("created_at");
                entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            });

            modelBuilder.Entity<AttendanceEvent>()
                .ToTable("tbl_t_attendance_event");

            modelBuilder.Entity<AttendanceRecord>()
                .ToTable("tbl_t_attendance_record");

            modelBuilder.Entity<AttendanceEvent>()
                .HasIndex(e => e.QrToken)
                .IsUnique();

            modelBuilder.Entity<AttendanceRecord>()
                .HasIndex(r => new { r.AttendanceEventId, r.Nik })
                .IsUnique();

            modelBuilder.Entity<AttendanceRecord>()
                .HasOne(r => r.AttendanceEvent)
                .WithMany(e => e.AttendanceRecords)
                .HasForeignKey(r => r.AttendanceEventId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<Coaching>()
                .ToTable("tbl_t_coaching");

            modelBuilder.Entity<CoachingParticipant>()
                .ToTable("tbl_t_coaching_participant");

            modelBuilder.Entity<Roster>()
                .ToTable("tbl_m_roster")
                .HasKey(r => r.Id);

            modelBuilder.Entity<SapQualityAssessment>()
                .ToTable("tbl_m_penilaian_kualitas_sap");

            // BBS mappings
            modelBuilder.Entity<BbsCategory>()
                .ToTable("tbl_m_bbs_category");

            modelBuilder.Entity<BbsTopic>()
                .ToTable("tbl_m_bbs_topic");

            modelBuilder.Entity<BbsBehavior>()
                .ToTable("tbl_m_bbs_behavior");

            modelBuilder.Entity<BbsObservation>()
                .ToTable("tbl_t_bbs_observation")
                .HasIndex(b => b.ObservationNo)
                .IsUnique();

            // FCI, RCI & DCI mappings
            modelBuilder.Entity<FciReport>()
                .ToTable("tbl_t_fci_report");

            modelBuilder.Entity<RciReport>()
                .ToTable("tbl_t_rci_report")
                .HasMany(r => r.Members)
                .WithOne(m => m.RciReport)
                .HasForeignKey(m => m.RciReportId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<RciMember>()
                .ToTable("tbl_t_rci_member");

            modelBuilder.Entity<DciReport>()
                .ToTable("tbl_t_dci_report");

            modelBuilder.Entity<SpiReport>()
                .ToTable("tbl_t_spi_report");

            modelBuilder.Entity<GciReport>()
                .ToTable("tbl_t_gci_report");

            // View mappings
            modelBuilder.Entity<KaryawanView>()
                .ToView("vw_karyawan")
                .HasKey(k => k.IdKaryawan);

            modelBuilder.Entity<PersonalView>()
                .ToView("vw_personal")
                .HasKey(p => p.IdPersonal);

            modelBuilder.Entity<PenggunaView>()
                .ToView("vw_pengguna")
                .HasKey(p => p.PenggunaId);

            modelBuilder.Entity<PerusahaanView>()
                .ToView("vw_perusahaan")
                .HasKey(p => p.PerusahaanId);

            modelBuilder.Entity<PerusahaanHierarchyRelationView>()
                .ToView("vw_m_hirarki_perusahaan")
                .HasNoKey();

            modelBuilder.Entity<DepartemenView>()
                .ToView("vw_departemen")
                .HasKey(d => d.DepartemenId);

            modelBuilder.Entity<JabatanView>()
                .ToView("vw_jabatan")
                .HasKey(j => j.JabatanId);

            modelBuilder.Entity<KaryawanJabatanMappingPreviewView>()
                .ToView("vw_r_karyawan_jabatan_mapping_preview")
                .HasKey(k => k.KaryawanId);

            modelBuilder.Entity<KaryawanJabatanMappingPreviewView>()
                .Property(k => k.ConfidenceScore)
                .HasPrecision(18, 2);

            modelBuilder.Entity<MitraRosterView>()
                .ToSqlQuery("SELECT karyawan_id, no_nik, hari_onsite, hari_offsite FROM ONE_DB_MITRA.dbo.vw_m_roster")
                .HasKey(r => r.KaryawanId);

            modelBuilder.Entity<MitraDepartmentDropdownView>()
                .ToSqlQuery("SELECT id_perusahaan, kode_perusahaan, nama_perusahaan, id_departemen, kode_departemen, nama_departemen, label_dropdown, perusahaan_status_aktif, departemen_status_aktif, perusahaan_deleted_at, group_label, option_label, sort_order FROM ONE_DB_MITRA.dbo.vw_m_departemen_dropdown")
                .HasNoKey();

            // Apply snake_case column names mapping
            foreach (var entity in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entity.GetProperties())
                {
                    property.SetColumnName(ConvertToSnakeCase(property.Name));
                }
            }
        }

        private static string ConvertToSnakeCase(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;

            // Special mappings to ensure 100% database schema compliance
            if (input == "NoNik") return "no_nik";
            if (input == "NoKtp") return "no_ktp";
            if (input == "Hp1") return "hp_1";
            if (input == "RJabatanId") return "r_jabatan_id";
            if (input == "CanScanMinePermit") return "can_scan_minepermit";

            var startUnderscore = System.Text.RegularExpressions.Regex.Replace(input, @"([a-z0-9])([A-Z])", "$1_$2");
            return startUnderscore.ToLower();
        }
    }
}

