using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WavenVoIP.Services
{
    public class ContactTombstone
    {
        [JsonPropertyName("deletedContactSourceId")] public string? DeletedContactSourceId { get; set; }
        [JsonPropertyName("googleContactId")]        public string? GoogleContactId        { get; set; }
        [JsonPropertyName("numeroNormalizado")]      public string? NumeroNormalizado      { get; set; }
        [JsonPropertyName("deletedAt")]              public DateTime DeletedAt             { get; set; }
        [JsonPropertyName("deletedBy")]              public string? DeletedBy              { get; set; }
        [JsonPropertyName("sourceType")]             public string  SourceType             { get; set; } = string.Empty;
    }

    public static class ContactTombstoneService
    {
        private static readonly string _path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WavenVoIP", "contact-tombstones.json");

        public static void Adicionar(ContactTombstone tombstone)
        {
            var lista = Carregar();
            lista.Add(tombstone);
            Salvar(lista);
        }

        public static void Remover(string? googleContactId, string? numeroNormalizado)
        {
            var lista = Carregar();
            lista.RemoveAll(t =>
                (!string.IsNullOrWhiteSpace(googleContactId) &&
                 string.Equals(t.GoogleContactId, googleContactId, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(numeroNormalizado) &&
                 string.Equals(t.NumeroNormalizado, numeroNormalizado, StringComparison.OrdinalIgnoreCase)));
            Salvar(lista);
        }

        public static bool EstaSuprimido(string? googleContactId, string? numeroNormalizado)
        {
            var lista = Carregar();
            return lista.Any(t =>
                (!string.IsNullOrWhiteSpace(googleContactId) &&
                 !string.IsNullOrWhiteSpace(t.GoogleContactId) &&
                 string.Equals(t.GoogleContactId, googleContactId, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(numeroNormalizado) &&
                 !string.IsNullOrWhiteSpace(t.NumeroNormalizado) &&
                 string.Equals(t.NumeroNormalizado, numeroNormalizado, StringComparison.OrdinalIgnoreCase)));
        }

        // v2.6.5 — desempenho: o sync do Google consultava EstaSuprimido para cada contato
        // (~10 mil), relendo e interpretando este arquivo a cada consulta. Carrega uma vez.
        public static Func<string?, string?, bool> CriarVerificador()
        {
            var lista = Carregar();
            if (lista.Count == 0) return (_, _) => false;
            var ids = new HashSet<string>(lista.Where(t => !string.IsNullOrWhiteSpace(t.GoogleContactId))
                .Select(t => t.GoogleContactId!), StringComparer.OrdinalIgnoreCase);
            var nums = new HashSet<string>(lista.Where(t => !string.IsNullOrWhiteSpace(t.NumeroNormalizado))
                .Select(t => t.NumeroNormalizado!), StringComparer.OrdinalIgnoreCase);
            return (googleId, numero) =>
                (!string.IsNullOrWhiteSpace(googleId) && ids.Contains(googleId)) ||
                (!string.IsNullOrWhiteSpace(numero) && nums.Contains(numero));
        }

        public static bool EstaSuprimidoPorWavenApiId(string wavenApiId)
        {
            if (string.IsNullOrWhiteSpace(wavenApiId)) return false;
            var lista = Carregar();
            return lista.Any(t =>
                !string.IsNullOrWhiteSpace(t.DeletedContactSourceId) &&
                string.Equals(t.DeletedContactSourceId, wavenApiId, StringComparison.OrdinalIgnoreCase));
        }

        public static List<ContactTombstone> Carregar()
        {
            try
            {
                if (!File.Exists(_path)) return new List<ContactTombstone>();
                return JsonSerializer.Deserialize<List<ContactTombstone>>(File.ReadAllText(_path))
                       ?? new List<ContactTombstone>();
            }
            catch { return new List<ContactTombstone>(); }
        }

        private static void Salvar(List<ContactTombstone> lista)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, JsonSerializer.Serialize(lista,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
