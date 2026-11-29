using System.Collections.Generic;
using Namines.Core.Enums;

namespace Namines.Core.Models;

public class ReviseRequest
{
    public string RevisionPrompt { get; set; } = string.Empty;
    public List<SchemaTable> SelectedTables { get; set; } = new();

    /// <summary>
    /// Canvas'taki tüm tablolar (salt-okunur L0 topolojik bağlam). Gönderildiğinde
    /// <see cref="SelectedTables"/> L1 düzenleme odağı olarak kalırken model tüm
    /// komşu FK sözleşmelerini görebilir ve silinmeyen tabloları kaybetmez.
    /// </summary>
    public List<SchemaTable>? AllTables { get; set; }

    public List<SchemaRelation> ExistingRelations { get; set; } = new();
    public string AIProvider { get; set; } = "Groq";
    public string ModelName { get; set; } = string.Empty;

    /// <summary>Hedef veritabanı motoru. Boşsa sağlayıcı ekinden veya varsayılandan çözülür.</summary>
    public DatabaseType? DbType { get; set; }

    /// <summary>
    /// Şemanın tetikleyicileri. Modelin bunları görmesi şart: göremediği bir
    /// trigger'ı düzeltemez ve motor uyuşmazlığı bulgusu (NSL024) hiçbir zaman
    /// kapanmaz — döngü bütçeyi boşa harcar.
    /// </summary>
    public List<SchemaTrigger> Triggers { get; set; } = new();

    /// <summary>Saklı yordamlar — <see cref="Triggers"/> ile aynı gerekçe.</summary>
    public List<SchemaStoredProcedure> StoredProcedures { get; set; } = new();

    /// <summary>Enum tipleri — <see cref="Triggers"/> ile aynı gerekçe.</summary>
    public List<SchemaEnum> Enums { get; set; } = new();
}
