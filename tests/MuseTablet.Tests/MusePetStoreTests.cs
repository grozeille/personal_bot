using MuseTablet.Muse;
using Xunit;

namespace MuseTablet.Tests;

public sealed class MusePetStoreTests
{
    private static readonly DateTime Day1Noon = new(2026, 12, 20, 12, 0, 0);

    private static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-pet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void FreshStore_FullEnergy_NotHungryBeforeNoon_HungryFromNoon()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MusePetStore(dir);
            Assert.Equal(5, store.Energy);
            Assert.False(store.IsHungry(Day1Noon.AddMinutes(-1))); // 11:59 : préparation école, pas de faim
            Assert.True(store.IsHungry(Day1Noon)); // midi : faim
            Assert.False(store.IsBathroomDue(Day1Noon));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DailyDecay_LosesOneBoltPerDay_WithCatchUp()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MusePetStore(dir);
            Assert.False(store.EnsureDay(Day1Noon)); // premier jour : aucune perte
            Assert.Equal(5, store.Energy);
            Assert.True(File.Exists(Path.Combine(dir, MusePetStore.FileName))); // date d'amorçage persistée dès le 1er jour

            store.RecordMeal(Day1Noon.AddHours(1));
            Assert.False(store.IsHungry(Day1Noon.AddHours(2)));
            Assert.False(store.IsHungry(Day1Noon.AddDays(1).AddHours(-4))); // lendemain 08:00 : avant midi, pas encore faim

            DateTime day2 = Day1Noon.AddDays(1);
            Assert.True(store.EnsureDay(day2));
            Assert.Equal(4, store.Energy);
            Assert.True(store.IsHungry(day2)); // faim le lendemain matin

            DateTime day5 = Day1Noon.AddDays(4);
            Assert.True(store.EnsureDay(day5)); // rattrapage : 3 jours de plus
            Assert.Equal(1, store.Energy);
            Assert.True(store.IsHungry(day5));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Meal_SchedulesBathroomInThirtyMinutes_ThenClearsOnRunnerWin()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MusePetStore(dir);
            DateTime meal = Day1Noon.AddHours(2);
            store.RecordMeal(meal);

            Assert.False(store.IsHungry(meal));
            Assert.False(store.IsBathroomDue(meal.AddMinutes(29)));
            Assert.True(store.IsBathroomDue(meal.AddMinutes(30)));
            Assert.True(store.IsBathroomDue(meal.AddMinutes(31)));

            Assert.True(store.ClearBathroom());
            Assert.False(store.IsBathroomDue(meal.AddMinutes(45)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Bathroom_ExpiresTheNextDay()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MusePetStore(dir);
            store.RecordMeal(Day1Noon); // échéance +30 min le jour même
            Assert.True(store.IsBathroomDue(Day1Noon.AddMinutes(30)));
            Assert.False(store.IsBathroomDue(Day1Noon.AddDays(1))); // lendemain : expiré
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnergyMirror_IncreaseCountsAsMeal_DecreaseDoesNot()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MusePetStore(dir);
            store.EnsureDay(Day1Noon);

            Assert.False(store.SetEnergyMirror(3, Day1Noon));
            Assert.Equal(3, store.Energy);
            Assert.True(store.IsHungry(Day1Noon));

            DateTime meal = Day1Noon.AddHours(2);
            Assert.True(store.SetEnergyMirror(4, meal));
            Assert.Equal(4, store.Energy);
            Assert.False(store.IsHungry(meal));
            Assert.False(store.IsBathroomDue(meal.AddMinutes(29)));
            Assert.True(store.IsBathroomDue(meal.AddMinutes(30)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void State_PersistsAcrossInstances()
    {
        string dir = NewTempDir();
        try
        {
            DateTime meal = Day1Noon.AddHours(1);
            var store = new MusePetStore(dir);
            store.EnsureDay(Day1Noon);
            store.SetEnergyMirror(2, Day1Noon);
            store.RecordMeal(meal);

            var reloaded = new MusePetStore(dir);
            Assert.Equal(2, reloaded.Energy);
            Assert.False(reloaded.IsHungry(meal.AddMinutes(5)));
            Assert.True(reloaded.IsBathroomDue(meal.AddMinutes(31)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
