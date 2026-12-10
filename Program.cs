using System.Collections.Concurrent;
using System.Security.Cryptography;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

var rooms = new ConcurrentDictionary<string, Room>(StringComparer.OrdinalIgnoreCase);
var lockObj = new object();

app.MapPost("/api/rooms", () =>
{
    lock (lockObj)
    {
        string code;
        do { code = NewCode(6); } while (rooms.ContainsKey(code));
        var room = new Room(code);
        rooms[code] = room;
        return Results.Ok(new { code = room.Code });
    }
});

app.MapGet("/api/rooms/{code}", (string code) =>
{
    lock (lockObj)
    {
        if (!rooms.TryGetValue(code, out var room))
            return Results.NotFound(new { error = "Комната не найдена" });
        return Results.Ok(new
        {
            code = room.Code,
            drawn = room.Drawn,
            count = room.Participants.Count,
            participants = room.Participants
                .Select(p => new { p.Id, p.Name, p.WishlistSaved }).ToList()
        });
    }
});

app.MapPost("/api/rooms/{code}/join", (string code, JoinRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Name))
        return Results.BadRequest(new { error = "Введите имя" });
    var name = req.Name.Trim();
    if (name.Length < 2) return Results.BadRequest(new { error = "Слишком короткое имя" });
    if (name.Length > 60) return Results.BadRequest(new { error = "Слишком длинное имя" });

    lock (lockObj)
    {
        if (!rooms.TryGetValue(code, out var room))
            return Results.NotFound(new { error = "Комната не найдена" });
        if (room.Drawn) return Results.BadRequest(new { error = "Жеребьёвка уже проведена" });
        if (room.Participants.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            return Results.BadRequest(new { error = "Такое имя уже есть" });
        if (room.Participants.Count >= 100)
            return Results.BadRequest(new { error = "Максимум 100 участников" });

        var p = new Participant(Guid.NewGuid().ToString("N"), name, NewToken());
        room.Participants.Add(p);
        return Results.Ok(new { id = p.Id, name = p.Name, token = p.Token });
    }
});

app.MapGet("/api/rooms/{code}/me", (string code, string? token) =>
{
    lock (lockObj)
    {
        if (!rooms.TryGetValue(code, out var room))
            return Results.NotFound(new { error = "Комната не найдена" });
        var p = room.Participants.FirstOrDefault(x => x.Token == token);
        if (p == null) return Results.Unauthorized();
        return Results.Ok(new { name = p.Name, wishlist = p.Wishlist, wishlistSaved = p.WishlistSaved });
    }
});

app.MapPost("/api/rooms/{code}/wishlist", (string code, string? token, WishlistRequest req) =>
{
    lock (lockObj)
    {
        if (!rooms.TryGetValue(code, out var room))
            return Results.NotFound(new { error = "Комната не найдена" });
        if (room.Drawn) return Results.BadRequest(new { error = "Жеребьёвка уже проведена" });

        var p = room.Participants.FirstOrDefault(x => x.Token == token);
        if (p == null) return Results.Unauthorized();

        p.Wishlist = (req.Items ?? new List<string>())
            .Select(x => (x ?? "").Trim())
            .Where(x => x.Length > 0)
            .Take(20)
            .ToList();
        p.WishlistSaved = true;

        bool justDrawn = false;
        if (room.Participants.Count >= 3
            && room.Participants.All(x => x.WishlistSaved && x.Wishlist.Count > 0))
        {
            justDrawn = TryDraw(room);
        }

        return Results.Ok(new { ok = true, drawn = room.Drawn, justDrawn });
    }
});

app.MapGet("/api/rooms/{code}/my-assignment", (string code, string? token) =>
{
    lock (lockObj)
    {
        if (!rooms.TryGetValue(code, out var room))
            return Results.NotFound(new { error = "Комната не найдена" });
        if (!room.Drawn) return Results.BadRequest(new { error = "Жеребьёвка ещё не проведена" });
        if (string.IsNullOrEmpty(token)) return Results.BadRequest(new { error = "Нет токена" });
        if (!room.Assignments.TryGetValue(token, out var receiver))
            return Results.NotFound(new { error = "Токен недействителен" });

        var giver = room.Participants.FirstOrDefault(p => p.Token == token);
        var receiverP = room.Participants.FirstOrDefault(p => p.Name == receiver);
        return Results.Ok(new
        {
            giver = giver?.Name,
            receiver,
            receiverWishlist = receiverP?.Wishlist ?? new List<string>()
        });
    }
});

app.Run();

static bool TryDraw(Room room)
{
    var names = room.Participants.Select(p => p.Name).ToArray();
    string[]? receivers = null;
    for (int attempt = 0; attempt < 500; attempt++)
    {
        var shuffled = names.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).ToArray();
        bool ok = true;
        for (int i = 0; i < names.Length; i++)
            if (names[i] == shuffled[i]) { ok = false; break; }
        if (ok) { receivers = shuffled; break; }
    }
    if (receivers == null) return false;

    room.Assignments.Clear();
    for (int i = 0; i < room.Participants.Count; i++)
        room.Assignments[room.Participants[i].Token] = receivers[i];
    room.Drawn = true;
    return true;
}

static string NewToken()
{
    Span<byte> bytes = stackalloc byte[16];
    RandomNumberGenerator.Fill(bytes);
    return Convert.ToHexString(bytes).ToLowerInvariant();
}

static string NewCode(int len)
{
    const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    Span<char> buf = stackalloc char[len];
    for (int i = 0; i < len; i++)
        buf[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
    return new string(buf);
}

class Room
{
    public string Code { get; }
    public List<Participant> Participants { get; } = new();
    public Dictionary<string, string> Assignments { get; } = new();
    public bool Drawn { get; set; }
    public Room(string code) { Code = code; }
}

class Participant
{
    public string Id { get; }
    public string Name { get; }
    public string Token { get; }
    public List<string> Wishlist { get; set; } = new();
    public bool WishlistSaved { get; set; }
    public Participant(string id, string name, string token)
    {
        Id = id; Name = name; Token = token;
    }
}

record JoinRequest(string Name);
record WishlistRequest(List<string>? Items);
