using System;

namespace Presensi.Services;

/// <summary>
/// Logika murni pendaftaran wajah CINCIN ARAH (port dari webview src/utils/cincinWajah.ts: jaga keduanya sejajar): hadap lurus dulu (acuan), lalu menoleh ke delapan arah;
/// tiap sektor cincin jadi hijau setelah satu foto arah diterima server. Satu sumber kebenaran: sektor yang disorot = kalimat petunjuk = sektor yang dinilai.
/// Konvensi (diukur dari model, lihat facerecog/arah.py): pose_yaw + = hidung ke kanan GAMBAR mentah, pose_pitch + = mendongak. Kiosk menampilkan pratinjau CERMIN
/// (CameraService membalik frame) sedangkan yang dikirim ke server frame MENTAH, jadi yaw layar = -pose_yaw. "Kanan" selalu berarti kanan LAYAR.
/// </summary>
public static class CincinArah
{
    public const int JumlahArah = 8;
    public const int TikPerSektor = 8;
    public const int TotalTik = JumlahArah * TikPerSektor;
    // 1.0 = yaw 16 derajat ATAU pitch 10 derajat (diagonal tiap sumbu sekitar 70%); server memakai lantai lebih rendah.
    public const double YawRef = 16;
    public const double PitchRef = 10;
    public const double MagMin = 0.85;
    public const double MagMaks = 2.8;
    /// <summary>Kepala boleh melenceng sejauh ini dari pusat sektor yang BELUM terisi dan tetap mengisinya.</summary>
    public const double ToleransiIsi = 40;
    // Komponen minimal per sumbu, sedikit di atas lantai server (arah.py: tunggal yaw 8 / pitch 5, serong 5.5 / 3.5).
    private const double SumbuMinTunggal = 0.57;
    private const double SumbuMinSerong = 0.38;
    /// <summary>Kepala harus bergeser sejauh ini dari pose foto arah sebelumnya: satu pose diam tidak boleh mengisi dua sektor dengan foto kembar.</summary>
    public const double GeserMin = 0.45;

    /// <summary>Apakah gerak kepala cukup untuk sektor k menurut aturan server?</summary>
    public static bool CukupUntuk(int k, double mag, double derajat)
    {
        var xn = mag * Math.Cos(derajat * Math.PI / 180);
        var yn = mag * Math.Sin(derajat * Math.PI / 180);
        var dx = (int)Math.Round(Math.Cos(k * 45 * Math.PI / 180));
        var dy = (int)Math.Round(Math.Sin(k * 45 * Math.PI / 180));
        var min = dx != 0 && dy != 0 ? SumbuMinSerong : SumbuMinTunggal;
        return (dx == 0 || dx * xn >= min) && (dy == 0 || dy * yn >= min);
    }

    /// <summary>Kode sudut ke server, urut berlawanan arah jarum jam dari kanan (indeks = nomor sektor, sudut = indeks x 45).</summary>
    public static readonly string[] Kode = { "right", "upright", "up", "upleft", "left", "downleft", "down", "downright" };

    public static readonly string[] Nama = { "kanan", "kanan atas", "atas", "kiri atas", "kiri", "kiri bawah", "bawah", "kanan bawah" };

    public static readonly string[] Perintah =
    {
        "Tengok perlahan ke kanan", "Tengok serong ke kanan atas", "Dongakkan kepala perlahan", "Tengok serong ke kiri atas",
        "Tengok perlahan ke kiri", "Tengok serong ke kiri bawah", "Tundukkan kepala perlahan", "Tengok serong ke kanan bawah",
    };

    /// <summary>Gerak kepala relatif terhadap acuan hadap lurus: besar (1.0 = ambang) dan sudut matematika 0..360 (0 = kanan layar, 90 = atas).</summary>
    public static (double Mag, double Derajat) Vektor(double poseYaw, double posePitch, double acuanYaw, double acuanPitch)
    {
        var xn = -(poseYaw - acuanYaw) / YawRef; // frame mentah, pratinjau cermin
        var yn = (posePitch - acuanPitch) / PitchRef;
        var derajat = (Math.Atan2(yn, xn) * 180 / Math.PI % 360 + 360) % 360;
        return (Math.Sqrt(xn * xn + yn * yn), derajat);
    }

    public static double SelisihSudut(double a, double b) => Math.Abs(((a - b) % 360 + 540) % 360 - 180);

    public static int SektorTerdekat(double derajat) => ((int)Math.Floor(derajat / 45 + 0.5) % JumlahArah + JumlahArah) % JumlahArah;

    /// <summary>Sudut matematika tanda ke-i; sektor k memuat tanda 8k-4 .. 8k+3, simetris di sekitar pusat sektor.</summary>
    public static double SudutTik(int i) => (i + 0.5) * 360.0 / TotalTik % 360;

    public static int SektorUntukTik(int i) => (i + TikPerSektor / 2) % TotalTik / TikPerSektor;

    /// <summary>Fase menoleh: wajah masih cukup di lingkaran, terang, dan tajam? Satu petunjuk atau null bila boleh dinilai arahnya (lebih longgar daripada fase hadap lurus).</summary>
    public static string? NilaiKetampakan(AnalisisWajah a, double frameW, double frameH, double kotakW, double kotakH)
    {
        var r = Math.Max(10, Math.Min(kotakW, kotakH) * GeometriWajah.LingkarR);
        if (a.Cx is { } cx && a.Cy is { } cy && a.Lebar is { } w && frameW > 0 && frameH > 0 && kotakW > 0 && kotakH > 0)
        {
            var skala = Math.Min(kotakW / frameW, kotakH / frameH);
            var x = kotakW / 2 + (cx - 0.5) * frameW * skala;
            var y = kotakH / 2 + (cy - 0.5) * frameH * skala;
            var rasio = w * frameW * skala / (r * 2);
            if (rasio < 0.5) return "Dekatkan wajah";
            if (rasio > 1.1) return "Mundur sedikit";
            var dx = x - kotakW / 2;
            var dy = y - kotakH * GeometriWajah.LingkarCy;
            if (Math.Sqrt(dx * dx + dy * dy) > 0.85 * r) return "Kembali ke dalam lingkaran";
        }
        if (a.Brightness is { } br && br < GeometriWajah.TerangMin) return "Cari tempat yang lebih terang";
        if (a.Brightness is { } br2 && br2 > GeometriWajah.TerangMaks) return "Terlalu silau, kurangi cahaya langsung ke wajah";
        if (a.Blur is { } bl && bl < GeometriWajah.BlurMin) return "Pelan-pelan, tahan sebentar";
        return null;
    }
}

/// <summary>Pelacak delapan sektor. Sektor terisi SEKETIKA begitu kepala mengarah ke sana (satu pembacaan, tanpa ditahan), urutan bebas.</summary>
public sealed class PelacakArah
{
    private readonly bool[] _selesai = new bool[CincinArah.JumlahArah];
    private int _terakhirSelesai = -1;
    private double? _terekamX, _terekamY; // pose foto arah terakhir
    private double _dilihatX, _dilihatY;

    public void Reset()
    {
        Array.Clear(_selesai, 0, _selesai.Length);
        _terakhirSelesai = -1;
        _terekamX = _terekamY = null;
    }

    public int JumlahSelesai
    {
        get
        {
            var n = 0;
            foreach (var s in _selesai) if (s) n++;
            return n;
        }
    }

    public bool SemuaSelesai => JumlahSelesai == CincinArah.JumlahArah;

    /// <summary>Sektor yang disorot: yang belum selesai pertama setelah sektor terakhir selesai. -1 bila semua selesai.</summary>
    public int Tujuan()
    {
        for (var n = 1; n <= CincinArah.JumlahArah; n++)
        {
            var k = ((_terakhirSelesai + n) % CincinArah.JumlahArah + CincinArah.JumlahArah) % CincinArah.JumlahArah;
            if (!_selesai[k]) return k;
        }
        return -1;
    }

    /// <summary>Isi 0 atau 1 tiap sektor (salinan untuk digambar di thread UI).</summary>
    public double[] Isi()
    {
        var hasil = new double[CincinArah.JumlahArah];
        for (var k = 0; k < hasil.Length; k++) hasil[k] = _selesai[k] ? 1 : 0;
        return hasil;
    }

    /// <summary>Satu pembacaan baik: sektor belum terisi yang paling dekat dengan arah kepala dan gerakannya cukup; -1 bila tidak ada.</summary>
    public int Catat(double mag, double derajat)
    {
        if (mag < CincinArah.MagMin || mag > CincinArah.MagMaks) return -1;
        double xn = mag * Math.Cos(derajat * Math.PI / 180), yn = mag * Math.Sin(derajat * Math.PI / 180);
        if (_terekamX is { } tx && _terekamY is { } ty && Math.Sqrt((xn - tx) * (xn - tx) + (yn - ty) * (yn - ty)) < CincinArah.GeserMin) return -1;
        _dilihatX = xn;
        _dilihatY = yn;
        var terbaik = -1;
        var selisihTerbaik = CincinArah.ToleransiIsi;
        for (var k = 0; k < CincinArah.JumlahArah; k++)
        {
            if (_selesai[k] || !CincinArah.CukupUntuk(k, mag, derajat)) continue;
            var d = CincinArah.SelisihSudut(derajat, k * 45);
            if (d <= selisihTerbaik) { terbaik = k; selisihTerbaik = d; }
        }
        return terbaik;
    }

    public void Selesaikan(int k)
    {
        _terekamX = _dilihatX;
        _terekamY = _dilihatY;
        _selesai[k] = true;
        _terakhirSelesai = k;
    }

    /// <summary>Server menolak foto sektor yang sudah terlanjur ditandai selesai: buka lagi.</summary>
    public void BatalSelesai(int k)
    {
        _terekamX = _terekamY = null;
        _selesai[k] = false;
        if (_terakhirSelesai == k) _terakhirSelesai = k - 1;
    }
}
