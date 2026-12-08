using Baat.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Baat.Infrastructure;

public sealed class ChatDb(DbContextOptions<ChatDb> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationMember> Members => Set<ConversationMember>();
    public DbSet<Message> Messages => Set<Message>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        model.Entity<UserAudit>().Property(a => a.Detail).HasMaxLength(500);
        model.Entity<UserAudit>().HasIndex(a => a.At);
        model.Entity<ApplicationUser>().Property(u => u.AccountStatus).HasMaxLength(20);
        model.Entity<ApplicationUser>().Property(u => u.AvatarContentType).HasMaxLength(30);
        model.Entity<Conversation>().HasOne(c => c.CreatedBy).WithMany()
            .HasForeignKey(c => c.CreatedById).OnDelete(DeleteBehavior.NoAction);
        model.Entity<Message>().HasOne(m => m.Sender).WithMany(u => u.Messages)
            .HasForeignKey(m => m.SenderId).OnDelete(DeleteBehavior.NoAction);
        model.Entity<Conversation>().Property<string>("DirectKey").HasMaxLength(64);
        model.Entity<Conversation>().HasIndex("DirectKey").IsUnique();
        model.Entity<Conversation>().Property(c => c.Name).HasMaxLength(80);
        model.Entity<ConversationMember>().HasIndex(m => new { m.UserId, m.ConversationId }).IsUnique();
        model.Entity<Message>().HasIndex(m => new { m.ConversationId, m.CreatedAt, m.Id });
        model.Entity<Message>().Property(m => m.Content).HasColumnType("nvarchar(max)");
        model.Entity<Message>().Property(m => m.RichContent).HasColumnType("nvarchar(max)");
        model.Entity<Message>().HasOne(m => m.ParentMessage).WithMany()
            .HasForeignKey(m => m.ParentMessageId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<DeliveryReceipt>().HasIndex(r => new { r.MessageId, r.UserId }).IsUnique();
        model.Entity<ReadReceipt>().HasIndex(r => new { r.MessageId, r.UserId }).IsUnique();
    }
}
