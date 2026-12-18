using Microsoft.EntityFrameworkCore;
using CodingAgents.Shared;

namespace CodingAgents.Server.Data;

public class ChatDbContext : DbContext
{
    public ChatDbContext(DbContextOptions<ChatDbContext> options) : base(options)
    {
    }

    public DbSet<ConversationSession> Sessions => Set<ConversationSession>();
    public DbSet<PersistedMessage> Messages => Set<PersistedMessage>();
    public DbSet<TeamWorkflow> Workflows => Set<TeamWorkflow>();
    public DbSet<WorkflowLog> WorkflowLogs => Set<WorkflowLog>();
    public DbSet<SystemSettings> Settings => Set<SystemSettings>();
    public DbSet<ModelConfiguration> ModelConfigurations => Set<ModelConfiguration>();
    public DbSet<AppCredential> AppCredentials => Set<AppCredential>();
    public DbSet<MemoryFact> MemoryFacts => Set<MemoryFact>();
    public DbSet<MessageEmbedding> MessageEmbeddings => Set<MessageEmbedding>();
    public DbSet<AgentMemoryEntry> AgentMemories => Set<AgentMemoryEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<AgentMemoryEntry>(e =>
        {
            e.Property(m => m.WorkspaceKey).HasMaxLength(400);
            e.Property(m => m.Role).HasMaxLength(100);
            e.HasIndex(m => new { m.WorkspaceKey, m.Role }).IsUnique();
        });

        modelBuilder.Entity<ConversationSession>()
            .HasMany(s => s.Messages)
            .WithOne()
            .HasForeignKey(m => m.SessionId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<TeamWorkflow>()
            .HasMany(w => w.Logs)
            .WithOne()
            .HasForeignKey(l => l.WorkflowId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
