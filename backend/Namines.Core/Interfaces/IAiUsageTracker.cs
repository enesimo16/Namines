namespace Namines.Core.Interfaces;

/// <summary>
/// Bir istek boyunca sağlayıcıdan dönen GERÇEK token kullanımını biriktirir.
///
/// <b>Neden var:</b> kota, tur başına sabit bir tahminle (2.500) düşülüyordu ve
/// sağlayıcının yanıtındaki <c>usage</c> bloğu hiç okunmuyordu. Kullanıcı
/// gelişmiş ayarlardan <c>max_tokens</c>'ı 32.000'e çekince gerçek harcama
/// tahminin 10 katını aşabiliyor, ama kotadan yine 2.500 düşülüyordu — yani
/// sayaç ölçmüyordu, sadece sayıyordu.
///
/// <b>Neden arayüz değişikliği DEĞİL:</b> <see cref="IAIService"/>'in sekiz
/// metodu var ve hepsi farklı şey döndürüyor. Her birine "bir de kullanım
/// döndür" eklemek sekiz imza değişikliği ve sekiz çağıran demekti. Kapsam
/// (scoped) bir toplayıcı, sağlayıcı katmanının yazdığı ve denetleyicinin
/// okuduğu tek bir yer sağlıyor — üstelik yalnızca şema üretimi değil,
/// revizyon/doküman/mock veri gibi bugün hiç ölçülmeyen yollar da kendiliğinden
/// ölçülür hâle geliyor.
/// </summary>
public interface IAiUsageTracker
{
    /// <summary>Sağlayıcının bildirdiği toplam token. Bilinmiyorsa çağrılmaz.</summary>
    void Record(int totalTokens);

    /// <summary>Bu istek boyunca biriken toplam. Hiç kayıt yoksa 0.</summary>
    int TotalTokens { get; }

    /// <summary>Sağlayıcı en az bir kez gerçek kullanım bildirdi mi?</summary>
    bool HasMeasurement { get; }

    /// <summary>
    /// Uç bu isteği MODELE GİTMEDEN yanıtladı (anlamsal önbellek isabeti, analiz edilecek tablo yok, deterministik
    /// yerel üretici). Kota uzlaştırması bunu "gerçek kullanım 0" sayar; ölçüm de varsa ölçüm kazanır.
    ///
    /// <b>Neden açık bir sinyal, çıkarım değil:</b> "hiç sağlayıcı çağrısı ölçülmedi" ile "modele gidilmedi" aynı şey
    /// değil: CoderAI çağrıyı istek kapsamının DIŞINDA (arka planda) yapıyor, ölçümsüz bir sağlayıcı usage bildirmiyor.
    /// Ölçüm yokluğunu 0 saymak bu yolları bedava yapardı; yalnızca kendinden emin olan uç 0 der.
    /// </summary>
    void RecordServedWithoutModel();

    /// <summary><see cref="RecordServedWithoutModel"/> en az bir kez çağrıldı mı?</summary>
    bool ServedWithoutModel { get; }

    /// <summary>Sağlayıcı katmanında bu istekte son kullanılan upstream model adı.</summary>
    void RecordModel(string model) { }

    /// <summary>Bu istekte kaydedilen son upstream model adı (yoksa null).</summary>
    string? LastModelUsed => null;
}
