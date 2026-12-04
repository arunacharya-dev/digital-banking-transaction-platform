using CoreBanking.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Data;

public class CoreBankingDbContext(DbContextOptions<CoreBankingDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<CoreTransaction> CoreTransactions => Set<CoreTransaction>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(account =>
        {
            account.ToTable("Accounts", t =>
                t.HasCheckConstraint("CK_Accounts_Balance_NonNegative", "[Balance] >= 0"));

            account.HasKey(a => a.Id);
            account.Property(a => a.AccountNumber).HasMaxLength(20).IsUnicode(false);
            account.HasIndex(a => a.AccountNumber).IsUnique();
            account.HasIndex(a => a.CustomerId);
            account.Property(a => a.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false);
            account.Property(a => a.Balance).HasPrecision(18, 2);
            account.Property(a => a.Status).HasConversion<string>().HasMaxLength(20).IsUnicode(false);
            account.Property(a => a.RowVersion).IsRowVersion();
        });

        modelBuilder.Entity<CoreTransaction>(tx =>
        {
            tx.ToTable("CoreTransactions", t =>
                t.HasCheckConstraint("CK_CoreTransactions_Amount_Positive", "[Amount] > 0"));

            tx.HasKey(x => x.Id);
            tx.HasIndex(x => x.ExecutionKey).IsUnique();
            tx.Property(x => x.RequestHash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
            tx.Property(x => x.Amount).HasPrecision(18, 2);
            tx.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsUnicode(false);
            tx.Property(x => x.DeclineReason).HasMaxLength(200);
            tx.Property(x => x.RowVersion).IsRowVersion();

            tx.HasOne(x => x.Account)
              .WithMany()
              .HasForeignKey(x => x.AccountId)
              .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
