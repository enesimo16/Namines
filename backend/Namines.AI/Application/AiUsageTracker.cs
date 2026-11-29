using System.Threading;
using Namines.Core.Interfaces;

namespace Namines.AI.Application;

/// <summary>
/// <see cref="IAiUsageTracker"/>'ın istek kapsamlı (scoped) uygulaması.
///
/// <b>Thread-safe:</b> şema hattı bir istekte birden çok sağlayıcı çağrısı
/// yapıyor (draft → inspect → repair) ve bunlar ileride paralelleşebilir.
/// <c>Interlocked</c> kullanmak, iki turun birbirinin artışını ezip harcamayı
/// eksik göstermesini engelliyor — eksik ölçüm, tam da düzeltmeye çalıştığımız
/// hatanın ta kendisi olurdu.
/// </summary>
public sealed class AiUsageTracker : IAiUsageTracker
{
    private int _total;
    private int _measurements;

    public void Record(int totalTokens)
    {
        if (totalTokens <= 0) return;
        Interlocked.Add(ref _total, totalTokens);
        Interlocked.Increment(ref _measurements);
    }

    public int TotalTokens => Volatile.Read(ref _total);

    public bool HasMeasurement => Volatile.Read(ref _measurements) > 0;

    private int _servedWithoutModel;
    private string? _lastModelUsed;

    public void RecordServedWithoutModel() => Interlocked.Exchange(ref _servedWithoutModel, 1);

    public bool ServedWithoutModel => Volatile.Read(ref _servedWithoutModel) == 1;

    public void RecordModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return;
        Volatile.Write(ref _lastModelUsed, model.Trim());
    }

    public string? LastModelUsed => Volatile.Read(ref _lastModelUsed);
}
