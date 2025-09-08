using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

var builder = WebApplication.CreateBuilder(args);


builder.Services.AddDbContext<AppDbContext>(opt =>
{
    opt.UseInMemoryDatabase("appdb");
    opt.AddInterceptors(new AuditShadowPropsInterceptor()); // auto timestamps
});

var app = builder.Build();

// Seed a sample row
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    if (!db.Posts.Any())
    {
        db.Posts.Add(new Post { Title = "Hello Ali", Content = "Shadow props demo" });
        db.SaveChanges();
    }
}

// ---------- Minimal API endpoints ----------

// List posts (global filter hides soft-deleted rows)
app.MapGet("/posts", async (AppDbContext db) =>
    await db.Posts
        .Select(p => new
        {
            p.Id,
            p.Title,
            p.Content,
            CreatedAtUtc = EF.Property<DateTime>(p, "created_at_utc"),
            UpdatedAtUtc = EF.Property<DateTime>(p, "updated_at_utc")
        })
        .ToListAsync());

// Get single post
app.MapGet("/posts/{id:int}", async (int id, AppDbContext db) =>
{
    var q = db.Posts.Where(p => p.Id == id)
        .Select(p => new
        {
            p.Id,
            p.Title,
            p.Content,
            CreatedAtUtc = EF.Property<DateTime>(p, "created_at_utc"),
            UpdatedAtUtc = EF.Property<DateTime>(p, "updated_at_utc")
        });

    var found = await q.FirstOrDefaultAsync();
    return found is null ? Results.NotFound() : Results.Ok(found);
});

// Create post (timestamps are set by interceptor)
app.MapPost("/posts", async (AppDbContext db, PostDto input) =>
{
    var post = new Post { Title = input.Title, Content = input.Content };
    db.Posts.Add(post);
    await db.SaveChangesAsync();

    var entry = db.Entry(post);
    return Results.Created($"/posts/{post.Id}", new
    {
        post.Id,
        post.Title,
        post.Content,
        CreatedAtUtc = entry.Property<DateTime>("created_at_utc").CurrentValue,
        UpdatedAtUtc = entry.Property<DateTime>("updated_at_utc").CurrentValue
    });
});

// Update post (updated_at_utc is refreshed by interceptor)
app.MapPut("/posts/{id:int}", async (int id, AppDbContext db, PostDto input) =>
{
    var post = await db.Posts.FindAsync(id);
    if (post is null) return Results.NotFound();

    post.Title = input.Title;
    post.Content = input.Content;
    await db.SaveChangesAsync();

    var entry = db.Entry(post);
    return Results.Ok(new
    {
        post.Id,
        post.Title,
        post.Content,
        CreatedAtUtc = entry.Property<DateTime>("created_at_utc").CurrentValue,
        UpdatedAtUtc = entry.Property<DateTime>("updated_at_utc").CurrentValue
    });
});

// Soft-delete via shadow property
app.MapDelete("/posts/{id:int}", async (int id, AppDbContext db) =>
{
    var post = await db.Posts.FindAsync(id);
    if (post is null) return Results.NotFound();

    db.Entry(post).Property<bool>("is_deleted").CurrentValue = true;
    await db.SaveChangesAsync();
    return Results.NoContent();
});

app.Run();

// -------- DTO --------
public record PostDto(string Title, string? Content);

// -------- Entity (no infra fields here) --------
public class Post
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Content { get; set; }
}

// -------- DbContext with shadow props & global filter --------
public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }
    public DbSet<Post> Posts => Set<Post>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var e = modelBuilder.Entity<Post>();

        // Shadow properties live in the EF model/database, not in the C# class
        e.Property<DateTime>("created_at_utc");
        e.Property<DateTime>("updated_at_utc");
        e.Property<bool>("is_deleted"); 

        // Global filter: hide soft-deleted rows
        e.HasQueryFilter(p => !EF.Property<bool>(p, "is_deleted"));
    }
}

// -------- Interceptor to set audit timestamps --------
public sealed class AuditShadowPropsInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        var ctx = eventData.Context;
        if (ctx is null) return base.SavingChanges(eventData, result);

        var now = DateTime.UtcNow;

        foreach (var entry in ctx.ChangeTracker.Entries())
        {
            if (entry.Metadata.FindProperty("created_at_utc") is not null &&
                entry.State == EntityState.Added)
                entry.Property("created_at_utc").CurrentValue = now;

            if (entry.Metadata.FindProperty("updated_at_utc") is not null &&
                (entry.State == EntityState.Added || entry.State == EntityState.Modified))
                entry.Property("updated_at_utc").CurrentValue = now;
        }

        return base.SavingChanges(eventData, result);
    }
}


