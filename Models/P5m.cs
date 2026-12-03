using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MBS_SAP.Models
{
    public class P5m
    {
        [Key]
        public int Id { get; set; }

        [MaxLength(500)]
        public string? FotoKegiatan { get; set; }

        [Required]
        public DateTime Tanggal { get; set; } = DateTime.Today;

        [Required]
        public TimeSpan Waktu { get; set; } = DateTime.Now.TimeOfDay;

        [Required]
        [MaxLength(150)]
        public string Nama { get; set; } = string.Empty;

        [Required]
        [MaxLength(50)]
        public string Nik { get; set; } = string.Empty;

        [MaxLength(150)]
        public string? Departemen { get; set; }

        [MaxLength(150)]
        public string? Area { get; set; }

        [MaxLength(150)]
        public string? Lokasi { get; set; }

        [MaxLength(250)]
        public string? DetilLokasi { get; set; }

        [MaxLength(250)]
        public string? Topik { get; set; }

        [MaxLength(250)]
        public string? Judul { get; set; }

        public string? Keterangan { get; set; }

        public string? ListPertanyaan { get; set; }

        [MaxLength(100)]
        public string? Jawaban { get; set; }

        public string? Catatan { get; set; }

        public int? PerusahaanId { get; set; }

        [Column("is_pekerja_lapangan")]
        public bool IsPekerjaLapangan { get; set; } = false;

        [Column("fatigue_json")]
        public string? FatigueJson { get; set; }

        [Column("pja_nik")]
        [MaxLength(50)]
        public string? PjaNik { get; set; }

        [Column("pja_nama")]
        [MaxLength(150)]
        public string? PjaNama { get; set; }

        [Column("pja_id")]
        public int? PjaId { get; set; }

        [Column("pja_departemen")]
        [MaxLength(100)]
        public string? PjaDepartemen { get; set; }

        [Column("atasan_nik")]
        [MaxLength(50)]
        public string? AtasanNik { get; set; }

        [Column("atasan_nama")]
        [MaxLength(150)]
        public string? AtasanNama { get; set; }

        [Column("is_deleted")]
        public bool IsDeleted { get; set; } = false;

        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }
}
