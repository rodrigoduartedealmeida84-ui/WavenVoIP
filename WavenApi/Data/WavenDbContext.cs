using Microsoft.EntityFrameworkCore;
using WavenApi.Models;

namespace WavenApi.Data;

public class WavenDbContext(DbContextOptions<WavenDbContext> options) : DbContext(options)
{
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<Favorito> Favoritos => Set<Favorito>();
    public DbSet<CompanyConfigEntry> CompanyConfig => Set<CompanyConfigEntry>();
    public DbSet<FavoritosGlobaisMeta> FavoritosGlobaisMeta => Set<FavoritosGlobaisMeta>();

    public DbSet<DiagnosticInstallation>    DiagnosticInstallations    => Set<DiagnosticInstallation>();
    public DbSet<DiagnosticSnapshot>        DiagnosticSnapshots        => Set<DiagnosticSnapshot>();
    public DbSet<DiagnosticIncident>        DiagnosticIncidents        => Set<DiagnosticIncident>();
    public DbSet<DiagnosticFinding>         DiagnosticFindings         => Set<DiagnosticFinding>();
    public DbSet<DiagnosticExceptionDetail> DiagnosticExceptionDetails => Set<DiagnosticExceptionDetail>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Contact>(e =>
        {
            e.HasKey(c => c.Id);
            e.HasIndex(c => c.NumeroNormalizado);
            e.HasIndex(c => c.AtualizadoEm);
            e.Property(c => c.Id).IsRequired();
            e.Property(c => c.Nome).IsRequired();
            e.Property(c => c.Numero).IsRequired();
            e.Property(c => c.NumeroNormalizado).IsRequired();
        });

        modelBuilder.Entity<Favorito>(e =>
        {
            e.HasKey(f => f.Id);
            // Garante que não duplica: mesmo contato + mesmo ramal + mesmo tipo
            e.HasIndex(f => new { f.ContactId, f.Ramal, f.TipoFavorito }).IsUnique();
            e.HasOne(f => f.Contact)
             .WithMany(c => c.Favoritos)
             .HasForeignKey(f => f.ContactId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CompanyConfigEntry>(e =>
        {
            e.HasKey(c => c.Id);
        });

        modelBuilder.Entity<FavoritosGlobaisMeta>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<DiagnosticInstallation>(e =>
        {
            e.HasKey(d => d.Id);
            e.HasIndex(d => d.LastSeenUtc);
        });

        modelBuilder.Entity<DiagnosticSnapshot>(e =>
        {
            e.HasKey(d => d.Id);
            e.HasIndex(d => new { d.InstallationId, d.TimestampUtc });
            e.HasIndex(d => d.TimestampUtc); // usado pela limpeza por retenção
        });

        modelBuilder.Entity<DiagnosticIncident>(e =>
        {
            e.HasKey(d => d.Id);
            e.HasIndex(d => new { d.InstallationId, d.TimestampUtc });
            e.HasIndex(d => d.Evento);
            e.HasIndex(d => d.TimestampUtc);
        });

        modelBuilder.Entity<DiagnosticFinding>(e =>
        {
            e.HasKey(d => d.Id);
            e.HasIndex(d => new { d.InstallationId, d.NormalizedUtc });
            e.HasIndex(d => d.Status);
            e.HasIndex(d => d.StartedUtc);
        });

        modelBuilder.Entity<DiagnosticExceptionDetail>(e =>
        {
            e.HasKey(d => d.Id);
            e.HasIndex(d => d.IncidentId);
            e.HasIndex(d => new { d.InstallationId, d.TimestampUtc });
        });
    }
}
