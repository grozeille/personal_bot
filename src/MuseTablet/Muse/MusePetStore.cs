using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

/// <summary>
/// État « petit compagnon » de Patate, persisté dans `%LOCALAPPDATA%\MuseTablet\patate-pet.json` :
/// - Énergie en éclairs (0–5) : −1 par jour calendaire (rattrapage si la tablette est éteinte),
///   regagnée en nourrissant Patate (recette réussie dans Recette Magique).
/// - Faim à partir de midi : le matin, Mayssam se prépare pour l'école — pas d'icône de faim.
///   À partir de 12 h, tant que Patate n'a pas mangé aujourd'hui (jour « Patate » = de midi à midi),
///   l'écran principal affiche UN seul éclair (pas le compteur) — voir MuseCanvasRenderer.HungerNeedRect.
/// - Toilette : 30 min après un repas, l'icône 🚽 apparaît (MuseCanvasRenderer.BathroomNeedRect)
///   jusqu'au jeu Patate Runner gagné ou au lendemain.
/// Source de vérité côté tablette ; la webapp Recette Magique garde son propre affichage local
/// et synchronise via les actions `energy_changed` / `game_won` du pont window.patate.
/// </summary>
internal sealed class MusePetStore
{
    public const string FileName = "patate-pet.json";
    public const int MaxEnergy = 5;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _stateDirectory;
    private readonly string _path;

    private int _energy = MaxEnergy;
    private string? _lastDecayDate;
    private string? _lastFedDate;
    private string? _bathroomDueUtc;

    private sealed class PetStateFile
    {
        [JsonPropertyName("energy")]
        public int Energy { get; set; } = MaxEnergy;

        [JsonPropertyName("lastDecayDate")]
        public string? LastDecayDate { get; set; }

        [JsonPropertyName("lastFedDate")]
        public string? LastFedDate { get; set; }

        [JsonPropertyName("bathroomDueUtc")]
        public string? BathroomDueUtc { get; set; }
    }

    public MusePetStore(string stateDirectory)
    {
        _stateDirectory = stateDirectory;
        _path = Path.Combine(stateDirectory, FileName);
        LoadLocked();
    }

    public int Energy
    {
        get { lock (_lock) return _energy; }
    }

    internal DateTimeOffset? BathroomDue
    {
        get { lock (_lock) return ParseDueLocked(); }
    }

    /// <summary>Applique la perte quotidienne (−1 éclair/jour, rattrapage inclus). Retourne true si l'énergie a baissé.</summary>
    public bool EnsureDay(DateTime now)
    {
        lock (_lock) return EnsureDayLocked(now);
    }

    /// <summary>Faim à partir de midi tant que Patate n'a pas mangé aujourd'hui (jour Patate = de midi à midi).</summary>
    public bool IsHungry(DateTime now)
    {
        lock (_lock)
        {
            EnsureDayLocked(now);
            return now.Hour >= 12 && !string.Equals(_lastFedDate, PetDayStr(now), StringComparison.Ordinal);
        }
    }

    /// <summary>L'envie de toilette est active entre l'échéance (+30 min après le repas) et la fin de la journée.</summary>
    public bool IsBathroomDue(DateTime now)
    {
        lock (_lock)
        {
            EnsureDayLocked(now);
            DateTimeOffset? due = ParseDueLocked();
            return due is { } d && d <= ToOffset(now) && PetDayStr(d.ToLocalTime().DateTime) == PetDayStr(now);
        }
    }

    /// <summary>
    /// Miroir de l'énergie affichée par Recette Magique (action `energy_changed`).
    /// Si le niveau augmente, c'est un repas : faim effacée aujourd'hui + toilette programmée à +30 min.
    /// </summary>
    public bool SetEnergyMirror(int energy, DateTime now)
    {
        lock (_lock)
        {
            EnsureDayLocked(now);
            int clamped = Math.Clamp(energy, 0, MaxEnergy);
            bool increased = clamped > _energy;
            bool changed = clamped != _energy;
            _energy = clamped;
            if (increased)
            {
                RecordMealLocked(now);
            }
            else if (changed)
            {
                SaveLocked();
            }
            return increased;
        }
    }

    /// <summary>Repas confirmé (victoire Recette Magique) : plus faim aujourd'hui, toilette dans 30 min. Ne change pas l'énergie (déjà synchronisée par energy_changed).</summary>
    public void RecordMeal(DateTime now)
    {
        lock (_lock)
        {
            EnsureDayLocked(now);
            RecordMealLocked(now);
            SaveLocked();
        }
    }

    /// <summary>Envie de toilette satisfaite (victoire Patate Runner).</summary>
    public bool ClearBathroom()
    {
        lock (_lock)
        {
            if (_bathroomDueUtc is null) return false;
            _bathroomDueUtc = null;
            SaveLocked();
            return true;
        }
    }

    private void RecordMealLocked(DateTime now)
    {
        _lastFedDate = PetDayStr(now);
        _bathroomDueUtc = ToOffset(now.AddMinutes(30)).ToString("o", CultureInfo.InvariantCulture);
    }

    private bool EnsureDayLocked(DateTime now)
    {
        string today = PetDayStr(now);
        if (_lastDecayDate is null)
        {
            _lastDecayDate = today;
            SaveLocked();
            return false;
        }
        long diff = DayNum(today) - DayNum(_lastDecayDate);
        if (diff < 0)
        {
            _lastDecayDate = today;
            SaveLocked();
            return false;
        }
        if (diff == 0) return false;
        int before = _energy;
        _energy = (int)Math.Max(0, _energy - diff);
        _lastDecayDate = today;
        SaveLocked();
        return _energy < before;
    }

    private DateTimeOffset? ParseDueLocked()
    {
        if (string.IsNullOrWhiteSpace(_bathroomDueUtc)) return null;
        return DateTimeOffset.TryParse(_bathroomDueUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset due)
            ? due
            : null;
    }

    private static DateTimeOffset ToOffset(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? new DateTimeOffset(dt) : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local));

    private static string TodayStr(DateTime now) => now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Jour Patate : la journée commence à midi (faim à midi, pas le matin avant l'école).</summary>
    private static string PetDayStr(DateTime now) => TodayStr(now.Hour >= 12 ? now : now.AddDays(-1));

    private static long DayNum(string date)
    {
        string[] p = date.Split('-');
        if (p.Length != 3) return 0;
        return DateTime.SpecifyKind(new DateTime(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2])), DateTimeKind.Utc)
            .Subtract(DateTime.UnixEpoch).Days;
    }

    private void LoadLocked()
    {
        try
        {
            if (!File.Exists(_path)) return;
            PetStateFile? data = JsonSerializer.Deserialize<PetStateFile>(File.ReadAllText(_path), JsonOpts);
            if (data is null) return;
            _energy = Math.Clamp(data.Energy, 0, MaxEnergy);
            _lastDecayDate = data.LastDecayDate;
            _lastFedDate = data.LastFedDate;
            _bathroomDueUtc = data.BathroomDueUtc;
        }
        catch
        {
            // État illisible : on repart sur les défauts (énergie pleine, jamais affamé depuis hier).
        }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new PetStateFile
            {
                Energy = _energy,
                LastDecayDate = _lastDecayDate,
                LastFedDate = _lastFedDate,
                BathroomDueUtc = _bathroomDueUtc,
            }, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
        }
    }
}
