using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenCvSharp;
using Presensi.Logging;
using Presensi.Services;
using Window = System.Windows.Window;

namespace Presensi;

/// <summary>
/// Pendaftaran wajah massal di kiosk: petugas memilih kelompok (kelas siswa, guru, atau pegawai), lalu mendaftarkan orangnya satu per satu. Gaya CINCIN ARAH (2026-12-03,
/// sama dengan web/HP): (1) hadap lurus di dalam lingkaran (foto depan = acuan), (2) menoleh ke delapan arah mengikuti sektor yang menyala; cincin putih jadi hijau tiap
/// foto arah diterima server (logika: Services/CincinArah). Mode "lanjut otomatis": begitu satu orang lengkap, orang berikutnya (urut abjad, yang sudah lengkap dilewati)
/// langsung dimulai tanpa klik; sebelum itu orang sebelumnya harus menyingkir dari kamera. Penolakan (wajah sudah terdaftar, mutu, jaringan) TIDAK menghentikan sesi:
/// tampil simbol besar, lalu sesi berjalan terus; hanya petugas yang menghentikan. Validasi akhir di server. Frame datang dari MainWindow (thread kamera) lewat
/// <see cref="TerimaFrameMentah"/>; semua pembaruan UI lewat Dispatcher.
/// </summary>
public partial class DaftarWajahWindow : Window
{
    private static readonly TimeSpan JedaAnalisis = TimeSpan.FromMilliseconds(180); // paling banyak dua analisis berjalan bersamaan (_sibuk)
    private const double TahanMs = 500;    // fase hadap lurus: posisi pas harus bertahan sekian ms (penilaian: Services/GeometriWajah)

    private const string PetunjukAwal = "Hadap lurus, taruh wajah di dalam lingkaran";

    private readonly WajahApiClient _api;
    private OrangWajah? _orang;            // orang yang sedang didaftarkan (diatur di UI thread sebelum _aktif = true)
    private string _jenis = "siswa";       // jenis kelompok yang sedang dikerjakan: siswa | guru | pegawai
    private string? _orangTerakhir;        // "jenis:id" orang yang terakhir dimulai; berganti orang = wajib ada jeda kosong
    private volatile bool _putar;          // false = fase hadap lurus, true = fase delapan arah
    private volatile bool _memeriksa;      // foto depan sedang diperiksa server: belum boleh lanjut
    private double _acuanYaw;
    private double _acuanPitch;
    private readonly PelacakArah _pelacak = new();
    private volatile int _sesi;            // naik tiap mulai/berhenti: hasil permintaan terlambat dari sesi lama diabaikan
    private volatile bool _aktif;
    private volatile bool _tertutup;
    private volatile bool _tungguKosong;   // menunggu kamera kosong (orang sebelumnya menyingkir) sebelum orang berikutnya dimulai
    private int _sibuk;                    // analisis yang sedang berjalan (maksimal 2: frame berikut tidak menunggu jawaban sebelumnya)
    private DateTime _terakhirAnalisis = DateTime.MinValue;
    private readonly PenahanPosisi _penahan = new(TahanMs);
    private volatile int _kotakW;          // ukuran kanvas pratinjau (diperbarui di UI thread, dibaca thread analisis)
    private volatile int _kotakH;
    // Foto dikirim di LATAR BELAKANG berurutan: cincin langsung hijau saat tertangkap, orangnya terus bergerak tanpa menunggu.
    private readonly object _kunci = new();           // melindungi _pelacak dan _diterima (thread analisis vs antrean)
    private readonly HashSet<string> _diterima = new();
    private Task _ekorKirim = Task.CompletedTask;
    private int _menunggu;                            // foto yang belum selesai dikirim
    private volatile int _generasi;                   // naik bila antrean dibuang: kiriman lama diabaikan
    private DateTime _tahanPesanHingga = DateTime.MinValue; // pesan penting tidak langsung ditimpa petunjuk berikutnya

    private enum Simbol { Ditolak, Gagal, Berhasil }
    private long _jedaSampai;          // tick UTC: selama simbol baru muncul, frame tidak dianalisis
    private bool _merah;               // lingkaran merah selama simbol penolakan tampil (UI thread)
    private readonly DispatcherTimer _tutupHasil = new();

    public DaftarWajahWindow(WajahApiClient api)
    {
        _api = api;
        InitializeComponent();
        _tutupHasil.Tick += (_, _) => SembunyikanHasil();
        Loaded += async (_, _) => await MuatKelompokAsync();
    }

    // ---- frame dari kamera (thread kamera; Mat dibuang oleh pemanggil) ----

    public void TerimaPreview(BitmapSource bitmap)
    {
        if (_tertutup) return;
        Dispatcher.BeginInvoke(() => KameraImage.Source = bitmap);
    }

    public void TerimaFrameMentah(Mat frame)
    {
        if (!_aktif || _tertutup) return;
        var sekarang = DateTime.UtcNow;
        if (sekarang.Ticks < Interlocked.Read(ref _jedaSampai)) return;
        if (sekarang - _terakhirAnalisis < JedaAnalisis) return;
        if (Interlocked.Increment(ref _sibuk) > 2) { Interlocked.Decrement(ref _sibuk); return; }
        _terakhirAnalisis = sekarang;
        Cv2.ImEncode(".jpg", frame, out byte[] jpeg);
        _ = ProsesAsync(jpeg, frame.Width, frame.Height);
    }

    private async Task ProsesAsync(byte[] jpeg, int frameW, int frameH)
    {
        try
        {
            var sesi = _sesi;
            var orang = _orang;
            var jenis = _jenis;
            if (orang == null || _memeriksa) return;
            bool semua;
            lock (_kunci) semua = _putar && _pelacak.SemuaSelesai;
            if (semua) { Tampil($"Lengkap! Menyimpan {Math.Max(0, _menunggu)} foto...", true); return; }

            var analisis = await _api.AnalisisAsync(jpeg).ConfigureAwait(false);
            if (!_aktif || _tertutup || sesi != _sesi) return;
            if (!analisis.Berhasil || analisis.Data is null) { Batal(); Tampil(analisis.Pesan ?? "Gagal menghubungi server, mencoba lagi...", false); return; }
            var a = analisis.Data;
            lock (_kunci) semua = _putar && _pelacak.SemuaSelesai;
            if (semua || _memeriksa) return; // jawaban yang datang setelah lengkap / selagi foto depan diperiksa tidak boleh mengubah status

            // Orang sebelumnya baru selesai: tunggu kamera kosong dulu, supaya wajahnya tidak terdaftar atas nama orang berikutnya.
            if (_tungguKosong)
            {
                _penahan.Reset();
                if (a.WajahTerdeteksi) { Tampil($"Menunggu {orang.Nama} maju. Orang sebelumnya silakan menyingkir dari kamera.", false); return; }
                _tungguKosong = false;
                _ = Dispatcher.BeginInvoke(new Action(() => { if (sesi == _sesi) SembunyikanHasil(); }));
                Tampil($"{orang.Nama}, silakan maju - {PetunjukAwal.ToLowerInvariant()}", false);
                return;
            }

            if (!a.WajahTerdeteksi) { Batal(); Tampil("Wajah belum terlihat - masuk ke lingkaran", false); return; }
            if (a.JumlahWajah > 1) { Batal(); Tampil("Hanya satu orang di dalam lingkaran", false); return; }

            _ = Dispatcher.BeginInvoke(new Action(() => { if (sesi == _sesi && !_tutupHasil.IsEnabled && !_tungguKosong) SembunyikanHasil(); }));

            if (!_putar)
            {
                // Fase 1: hadap lurus. Letak di lingkaran dinilai di koordinat TAMPILAN (GeometriWajah), hadap/dongak/miring dari pose 3D, lalu ditahan.
                var saran = GeometriWajah.Nilai(a, frameW, frameH, _kotakW, _kotakH);
                var (isi, siapLurus) = _penahan.Catat(saran is null, DateTime.UtcNow);
                if (saran is not null) { Tampil(saran, false, isi); return; }
                if (a.PoseYaw is not { } yawLurus || a.PosePitch is not { } pitchLurus) { Tampil("Pose wajah belum terbaca, tahan sebentar", false, isi); return; }
                if (!siapLurus) { Tampil("Tahan posisi...", true, isi); return; }
                _penahan.Reset();
                // Foto depan DITUNGGU: server memeriksa wajah ganda dan mutu dulu. Layar tidak boleh bilang "terekam" sebelum diterima.
                lock (_kunci)
                {
                    if (_putar || _memeriksa) return; // analisis lain yang berjalan bersamaan sudah menanganinya
                    _memeriksa = true;
                }
                try
                {
                    Tampil("Memeriksa wajah...", true, tahanPesanMs: 60000);
                    var depan = await _api.KirimSampelAsync(jenis, orang.Id, "front", jpeg, yawLurus, pitchLurus, false).ConfigureAwait(false);
                    for (var coba = 1; coba < 3 && !depan.Berhasil && depan.GagalJaringan && sesi == _sesi; coba++)
                    {
                        await Task.Delay(700).ConfigureAwait(false);
                        depan = await _api.KirimSampelAsync(jenis, orang.Id, "front", jpeg, yawLurus, pitchLurus, false).ConfigureAwait(false);
                    }
                    if (!_aktif || _tertutup || sesi != _sesi) return;
                    if (depan.Duplikat)
                    {
                        // Wajah orang lain yang sudah terdaftar: tolak dengan simbol besar, sesi TETAP berjalan. Nama yang sama menunggu sampai wajah itu menyingkir
                        // (tidak otomatis pindah nama, supaya orang berikutnya tidak terdaftar atas nama yang salah).
                        var pesan = depan.Pesan ?? "Wajah ini sudah terdaftar atas nama orang lain.";
                        _tungguKosong = true;
                        Jeda(2500);
                        await Dispatcher.InvokeAsync(() => { if (sesi == _sesi) TampilHasil(Simbol.Ditolak, "Wajah sudah terdaftar", pesan, 0); });
                        Tampil($"Silakan menyingkir dari kamera. Menunggu {orang.Nama} maju.", false, tahanPesanMs: 2500);
                        return;
                    }
                    if (!depan.Berhasil)
                    {
                        var alasan = depan.Pesan ?? "Coba lagi";
                        Jeda(2000);
                        await Dispatcher.InvokeAsync(() => { if (sesi == _sesi) TampilHasil(Simbol.Gagal, depan.GagalJaringan ? "Koneksi gagal" : "Foto ditolak", alasan, 2000); });
                        Tampil("Foto ditolak: " + alasan, false, tahanPesanMs: 2000);
                        return;
                    }
                    lock (_kunci)
                    {
                        _diterima.Add("front");
                        _acuanYaw = yawLurus;
                        _acuanPitch = pitchLurus;
                        _pelacak.Reset();
                        _putar = true;
                    }
                    Tampil("Wajah depan terekam. Sekarang gerakkan kepala ke segala arah", true, tahanPesanMs: 1500);
                }
                finally
                {
                    _memeriksa = false;
                }
                return;
            }

            // Fase 2: delapan arah, diukur relatif terhadap pose hadap lurus.
            var ganggu = CincinArah.NilaiKetampakan(a, frameW, frameH, _kotakW, _kotakH);
            if (ganggu is not null) { Tampil(ganggu, false); return; }
            if (a.PoseYaw is not { } yaw || a.PosePitch is not { } pitch) { Tampil("Pose wajah belum terbaca, tahan sebentar", false); return; }
            var (mag, derajat) = CincinArah.Vektor(yaw, pitch, _acuanYaw, _acuanPitch);
            if (mag > CincinArah.MagMaks) { Tampil("Terlalu jauh menoleh, kembali sedikit", false); return; }

            int indeks, tujuan;
            lock (_kunci)
            {
                indeks = _pelacak.Catat(mag, derajat);
                if (indeks >= 0) _pelacak.Selesaikan(indeks); // sektor langsung hijau; pengiriman menyusul
                tujuan = _pelacak.Tujuan();
            }
            if (indeks >= 0) Antrekan(jenis, orang, CincinArah.Kode[indeks], jpeg, _acuanYaw, _acuanPitch);
            var sedikitLagi = indeks < 0 && tujuan >= 0 && mag >= 0.4 && CincinArah.SelisihSudut(derajat, tujuan * 45) <= CincinArah.ToleransiIsi;
            Tampil(tujuan < 0 ? "Selesai merekam, tunggu sebentar..." : sedikitLagi ? $"Sedikit lagi ke {CincinArah.Nama[tujuan]}" : CincinArah.Perintah[tujuan], indeks >= 0);
        }
        catch (Exception ex)
        {
            Log.Error("[Wajah] Gagal memproses frame pendaftaran", ex);
        }
        finally
        {
            Interlocked.Decrement(ref _sibuk);
        }
    }

    private void Batal()
    {
        _penahan.Reset();
    }

    // ---- simbol hasil ----

    private void Jeda(int ms) => Interlocked.Exchange(ref _jedaSampai, DateTime.UtcNow.AddMilliseconds(ms).Ticks);

    /// <summary>UI thread. durasiMs 0 = bertahan sampai kamera kosong / sesi berganti.</summary>
    private void TampilHasil(Simbol simbol, string judul, string rinci, int durasiMs)
    {
        if (_tertutup) return;
        _tutupHasil.Stop();
        HasilBulat.Fill = new SolidColorBrush(simbol == Simbol.Berhasil ? Color.FromRgb(0x22, 0xC5, 0x5E) : simbol == Simbol.Gagal ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0xEF, 0x44, 0x44));
        HasilTanda.Data = Geometry.Parse(simbol == Simbol.Berhasil ? "M 55,105 L 88,138 L 148,66" : simbol == Simbol.Gagal ? "M 100,50 L 100,118 M 100,150 L 100,151" : "M 62,62 L 138,138 M 138,62 L 62,138");
        HasilJudul.Text = judul;
        HasilRinci.Text = rinci;
        HasilOverlay.Visibility = Visibility.Visible;
        _merah = simbol == Simbol.Ditolak;
        GambarCincin(_gambar);
        if (durasiMs <= 0) return;
        _tutupHasil.Interval = TimeSpan.FromMilliseconds(durasiMs);
        _tutupHasil.Start();
    }

    private void SembunyikanHasil()
    {
        _tutupHasil.Stop();
        if (HasilOverlay.Visibility != Visibility.Visible) return;
        HasilOverlay.Visibility = Visibility.Collapsed;
        _merah = false;
        GambarCincin(_gambar);
    }

    // ---- antrean kirim ----

    private void BuangAntrean()
    {
        _generasi++;
        lock (_kunci) _diterima.Clear();
        Interlocked.Exchange(ref _menunggu, 0);
    }

    private void Antrekan(string jenis, OrangWajah orang, string kode, byte[] jpeg, double refYaw, double refPitch)
    {
        var generasi = _generasi;
        Interlocked.Increment(ref _menunggu);
        var sebelum = _ekorKirim;
        _ekorKirim = Task.Run(async () =>
        {
            await sebelum.ConfigureAwait(false);
            await KirimSatuAsync(generasi, jenis, orang, kode, jpeg, refYaw, refPitch).ConfigureAwait(false);
        });
    }

    private async Task KirimSatuAsync(int generasi, string jenis, OrangWajah orang, string kode, byte[] jpeg, double refYaw, double refPitch)
    {
        try
        {
            if (generasi != _generasi || _tertutup) return;
            bool terakhir; // hanya foto yang melengkapi sembilan: server lalu membuang sampel lama
            lock (_kunci) terakhir = !_diterima.Contains(kode) && _diterima.Count == CincinArah.JumlahArah; // sudah termasuk foto depan
            var kirim = await _api.KirimSampelAsync(jenis, orang.Id, kode, jpeg, refYaw, refPitch, terakhir).ConfigureAwait(false);
            for (var coba = 1; coba < 3 && !kirim.Berhasil && kirim.GagalJaringan && generasi == _generasi; coba++)
            {
                await Task.Delay(700).ConfigureAwait(false);
                kirim = await _api.KirimSampelAsync(jenis, orang.Id, kode, jpeg, refYaw, refPitch, terakhir).ConfigureAwait(false);
            }
            if (generasi != _generasi || _tertutup) return;
            Interlocked.Decrement(ref _menunggu);

            if (kirim.Berhasil)
            {
                bool lengkap;
                lock (_kunci) { _diterima.Add(kode); lengkap = _diterima.Count == CincinArah.JumlahArah + 1; }
                if (lengkap)
                {
                    _aktif = false;
                    await await Dispatcher.InvokeAsync(() => OrangSelesaiAsync(orang));
                }
                return;
            }

            var alasan = kirim.Pesan ?? "coba lagi";
            var k = Array.IndexOf(CincinArah.Kode, kode);
            lock (_kunci) _pelacak.BatalSelesai(k);
            Tampil($"Ulangi arah {CincinArah.Nama[k]}: {alasan}", false, tahanPesanMs: 2500);
        }
        catch (Exception ex)
        {
            Log.Error("[Wajah] Gagal mengirim foto pendaftaran", ex);
        }
    }

    /// <summary>Petunjuk + gambar cincin. tahan = isi busur fase hadap lurus (0..1).</summary>
    private void Tampil(string petunjuk, bool bagus, double tahan = 0, int tahanPesanMs = 0)
    {
        if (_tertutup) return;
        Gambar gambar;
        int selesai;
        lock (_kunci)
        {
            gambar = new Gambar(_putar, _pelacak.Isi(), _putar ? _pelacak.Tujuan() : -1, bagus, tahan);
            selesai = _pelacak.JumlahSelesai;
        }
        var sesi = _sesi;
        var gantiPesan = tahanPesanMs > 0 || DateTime.UtcNow >= _tahanPesanHingga;
        if (tahanPesanMs > 0) _tahanPesanHingga = DateTime.UtcNow.AddMilliseconds(tahanPesanMs);
        Dispatcher.BeginInvoke(() =>
        {
            if (sesi != _sesi) return;
            if (gantiPesan) PetunjukText.Text = petunjuk;
            LangkahText.Text = _orang is null || !_aktif ? ""
                : gambar.Putar ? $"{_orang.Nama} - {selesai} dari {CincinArah.JumlahArah} arah" : $"{_orang.Nama} - langkah 1: hadap lurus";
            GambarCincin(_aktif ? gambar : null);
        });
    }

    // ---- lingkaran + cincin ----

    private sealed class Gambar
    {
        public Gambar(bool putar, double[] isi, int tujuan, bool bagus, double tahan)
        {
            Putar = putar; Isi = isi; Tujuan = tujuan; Bagus = bagus; Tahan = tahan;
        }
        public bool Putar { get; }
        public double[] Isi { get; }
        public int Tujuan { get; }
        public bool Bagus { get; }
        public double Tahan { get; }
        public static Gambar Awal() => new(false, new double[CincinArah.JumlahArah], -1, false, 0);
    }

    private Gambar? _gambar;

    private void CincinCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _kotakW = (int)CincinCanvas.ActualWidth;
        _kotakH = (int)CincinCanvas.ActualHeight;
        GambarCincin(_gambar);
    }

    private void GambarCincin(Gambar? g)
    {
        _gambar = g;
        var w = CincinCanvas.ActualWidth;
        var h = CincinCanvas.ActualHeight;
        CincinCanvas.Children.Clear();
        if (g is null || w < 50 || h < 50) return;

        var cx = w / 2;
        var cy = h * GeometriWajah.LingkarCy;
        var r = Math.Min(w, h) * GeometriWajah.LingkarR;
        var hijau = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
        var putih = new SolidColorBrush(Colors.White);
        var putihRedup = new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF));
        var alas = new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0)); // alas gelap: garis tetap terbaca di latar yang sangat terang
        var warnaLingkar = _merah ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)) : g.Bagus || g.Putar ? hijau : new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

        TambahLingkaran(cx, cy, r, alas, 8);
        TambahLingkaran(cx, cy, r, warnaLingkar, 3.5);

        // Fase hadap lurus: busur kemajuan menahan.
        if (!g.Putar && g.Tahan > 0.02)
        {
            var sudutAkhir = Math.Min(0.999, g.Tahan) * Math.PI * 2 - Math.PI / 2;
            var busur = new PathFigure { StartPoint = new System.Windows.Point(cx, cy - r) };
            busur.Segments.Add(new ArcSegment(new System.Windows.Point(cx + Math.Cos(sudutAkhir) * r, cy + Math.Sin(sudutAkhir) * r), new System.Windows.Size(r, r), 0,
                g.Tahan > 0.5, SweepDirection.Clockwise, true));
            var bentuk = new PathGeometry();
            bentuk.Figures.Add(busur);
            CincinCanvas.Children.Add(new System.Windows.Shapes.Path { Data = bentuk, Stroke = hijau, StrokeThickness = 6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }

        // 64 tanda: 8 per arah. Hijau = selesai, putih tebal berdenyut = arah yang disorot, putih = belum.
        var semua = new GeometryGroup();
        var lit = new GeometryGroup();
        var target = new GeometryGroup();
        var normal = new GeometryGroup();
        for (var i = 0; i < CincinArah.TotalTik; i++)
        {
            var rad = -CincinArah.SudutTik(i) * Math.PI / 180;
            var k = CincinArah.SektorUntukTik(i);
            var urut = (i + CincinArah.TikPerSektor / 2) % CincinArah.TikPerSektor;
            var isi = g.Putar ? g.Isi[k] : 0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            var garis = new LineGeometry(new System.Windows.Point(cx + cos * (r + 10), cy + sin * (r + 10)), new System.Windows.Point(cx + cos * (r + 24), cy + sin * (r + 24)));
            semua.Children.Add(garis);
            if (urut < isi * CincinArah.TikPerSektor - 1e-9) lit.Children.Add(garis);
            else if (g.Putar && k == g.Tujuan) target.Children.Add(garis);
            else normal.Children.Add(garis);
        }
        TambahTanda(semua, alas, 9);
        TambahTanda(normal, putihRedup, 4.5);
        var sorot = TambahTanda(target, putih, 6.5);
        sorot.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0.3, TimeSpan.FromMilliseconds(550)) { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        TambahTanda(lit, hijau, 5);
    }

    private void TambahLingkaran(double cx, double cy, double r, Brush warna, double tebal)
    {
        var lingkar = new Ellipse { Width = r * 2, Height = r * 2, Stroke = warna, StrokeThickness = tebal };
        Canvas.SetLeft(lingkar, cx - r);
        Canvas.SetTop(lingkar, cy - r);
        CincinCanvas.Children.Add(lingkar);
    }

    private System.Windows.Shapes.Path TambahTanda(Geometry bentuk, Brush warna, double tebal)
    {
        var jalur = new System.Windows.Shapes.Path { Data = bentuk, Stroke = warna, StrokeThickness = tebal, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        CincinCanvas.Children.Add(jalur);
        return jalur;
    }

    // ---- daftar kelompok / orang ----

    private async Task MuatKelompokAsync()
    {
        InfoText.Text = "Memuat daftar kelompok...";
        var hasil = await _api.DaftarKelompokAsync();
        if (_tertutup) return;
        if (!hasil.Berhasil || hasil.Data is null) { InfoText.Text = hasil.Pesan ?? "Gagal memuat kelompok."; return; }
        KelompokCombo.ItemsSource = hasil.Data;
        InfoText.Text = hasil.Data.Count == 0
            ? "Belum ada orang aktif untuk perangkat ini."
            : "Hijau = lengkap, kuning = sebagian, abu-abu = belum. Orang tua tetap bisa melihat status dan mendaftar ulang dari aplikasi HP.";
    }

    private async void KelompokCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (KelompokCombo.SelectedItem is KelompokWajah kelompok) await MuatOrangAsync(kelompok);
    }

    private async Task MuatOrangAsync(KelompokWajah kelompok)
    {
        var hasil = await _api.DaftarOrangAsync(kelompok.Kunci);
        // Pengguna bisa saja sudah pindah kelompok selama menunggu - abaikan hasil basi.
        if (_tertutup || KelompokCombo.SelectedItem != kelompok) return;
        if (!hasil.Berhasil || hasil.Data is null) { InfoText.Text = hasil.Pesan ?? "Gagal memuat daftar."; return; }
        _jenis = kelompok.Jenis;
        OrangList.ItemsSource = hasil.Data;
        var lengkap = hasil.Data.Count(o => o.Status == "lengkap");
        var sebagian = hasil.Data.Count(o => o.Status == "sebagian");
        kelompok.Jumlah = hasil.Data.Count;
        kelompok.Lengkap = lengkap;
        RingkasanText.Text = $"Lengkap {lengkap} • Sebagian {sebagian} • Belum {hasil.Data.Count - lengkap - sebagian} (dari {hasil.Data.Count})";
    }

    private void OrangList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        MulaiButton.IsEnabled = !_aktif && OrangList.SelectedItem is OrangWajah;
    }

    // ---- kendali ----

    private void Mulai_Click(object sender, RoutedEventArgs e)
    {
        if (OrangList.SelectedItem is not OrangWajah orang || _aktif) return;
        if (orang.Status == "lengkap"
            && MessageBox.Show(this, $"{orang.Nama} sudah terdaftar lengkap. Daftarkan ulang (menggantikan yang lama)?", "Sudah lengkap", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        MulaiUntuk(orang);
    }

    private void MulaiUntuk(OrangWajah orang)
    {
        var kunci = $"{_jenis}:{orang.Id}";
        _tungguKosong = _orangTerakhir != null && _orangTerakhir != kunci; // berganti orang: tunggu kamera kosong dulu
        _orangTerakhir = kunci;
        _sesi++;
        BuangAntrean();
        _tahanPesanHingga = DateTime.MinValue;
        _memeriksa = false;
        Jeda(0);
        SembunyikanHasil();
        _orang = orang;
        _putar = false;
        lock (_kunci) _pelacak.Reset();
        _penahan.Reset();
        KelompokCombo.IsEnabled = false;
        OrangList.IsEnabled = false;
        MulaiButton.IsEnabled = false;
        BerhentiButton.IsEnabled = true;
        PetunjukText.Text = _tungguKosong ? $"Menunggu {orang.Nama} maju. Orang sebelumnya silakan menyingkir dari kamera." : PetunjukAwal;
        LangkahText.Text = $"{orang.Nama} - langkah 1: hadap lurus";
        _aktif = true; // terakhir: thread kamera mulai memproses setelah status siap
        GambarCincin(Gambar.Awal());
    }

    private void Berhenti_Click(object sender, RoutedEventArgs e) => Selesai("Dihentikan. Pilih orang lalu tekan Mulai.");

    private void Selesai(string pesan)
    {
        _aktif = false;
        _sesi++;
        SembunyikanHasil();
        BuangAntrean();
        KelompokCombo.IsEnabled = true;
        OrangList.IsEnabled = true;
        BerhentiButton.IsEnabled = false;
        MulaiButton.IsEnabled = OrangList.SelectedItem is OrangWajah;
        PetunjukText.Text = pesan;
        LangkahText.Text = "";
        GambarCincin(null);
    }

    /// <summary>Semua foto diterima: muat ulang status, lalu (mode otomatis) mulai orang berikutnya yang belum lengkap sesuai urutan abjad.</summary>
    private async Task OrangSelesaiAsync(OrangWajah orang)
    {
        Selesai($"✓ {orang.Nama} selesai didaftarkan.");
        if (KelompokCombo.SelectedItem is not KelompokWajah kelompok) return;
        await MuatOrangAsync(kelompok);
        if (_tertutup || _aktif || OrangList.ItemsSource is not List<OrangWajah> baru) return;
        var idx = baru.FindIndex(o => o.Id == orang.Id);
        var berikut = baru.Skip(idx + 1).FirstOrDefault(o => o.Status != "lengkap") ?? baru.FirstOrDefault(o => o.Status != "lengkap");
        if (berikut is null)
        {
            PetunjukText.Text = $"✓ {orang.Nama} selesai. Semua di kelompok ini sudah lengkap.";
            TampilHasil(Simbol.Berhasil, orang.Nama, "Terdaftar. Semua di kelompok ini sudah lengkap.", 3000);
            OrangList.SelectedItem = baru.FirstOrDefault(o => o.Id == orang.Id);
            return;
        }
        if (berikut.Id == orang.Id)
        {
            // Server belum mencatat sampel orang ini: beri tahu dengan jelas, lalu ulangi setelah kamera kosong (sesi tidak berhenti sendiri).
            OrangList.SelectedItem = berikut;
            _orangTerakhir = "";
            MulaiUntuk(berikut);
            Jeda(3000);
            TampilHasil(Simbol.Gagal, "Belum tercatat lengkap", $"{orang.Nama} diulang. Periksa koneksi internet.", 3000);
            return;
        }
        OrangList.SelectedItem = berikut;
        if (LanjutOtomatisCheck.IsChecked == true) { MulaiUntuk(berikut); Jeda(2000); }
        else PetunjukText.Text = $"✓ {orang.Nama} selesai. Pilih orang berikutnya.";
        TampilHasil(Simbol.Berhasil, orang.Nama, "Berhasil didaftarkan", 2000);
    }

    private void Tutup_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _aktif = false;
        _tertutup = true;
        _tutupHasil.Stop();
    }
}
