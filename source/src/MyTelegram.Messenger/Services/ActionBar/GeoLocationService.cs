using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.ActionBar;

/// <summary>
/// Persists user geolocation advertisements for <c>contacts.getLocated</c> and computes Haversine
/// distances for nearby users, geogroups, and <c>peerSettings.geo_distance</c>.
/// See https://corefork.telegram.org/api/nearby and https://corefork.telegram.org/api/action-bar
/// </summary>
public sealed class UserLocationDocument
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public double Lat { get; set; }
    public double Long { get; set; }
    public int ExpiresAt { get; set; }
    public int UpdatedAt { get; set; }
}

public sealed record NearbyUserResult(long UserId, int DistanceMeters, int ExpiresAt);
public sealed record NearbyGeoChannelResult(long ChannelId, int DistanceMeters);

public interface IGeoLocationService
{
    Task SaveUserLocationAsync(long userId, double lat, double lon, int? selfExpires, int now);
    Task<List<NearbyUserResult>> FindNearbyUsersAsync(long selfUserId, double lat, double lon, int now, int maxDistanceMeters = 12_000);
    Task<List<NearbyGeoChannelResult>> FindNearbyGeoChannelsAsync(double lat, double lon, int maxDistanceMeters = 12_000);
    Task<int?> TryGetContactDistanceMetersAsync(long advertisingUserId, long contactingUserId, int now);
}

public sealed class GeoLocationService(IMongoDatabase mongoDatabase)
    : IGeoLocationService, ISingletonDependency
{
    public const string CollectionName = "user_locations";
    private const int ContactingLocationFreshnessSeconds = 24 * 60 * 60;

    private IMongoCollection<UserLocationDocument> Locations =>
        mongoDatabase.GetCollection<UserLocationDocument>(CollectionName);

    public async Task SaveUserLocationAsync(long userId, double lat, double lon, int? selfExpires, int now)
    {
        if (double.IsNaN(lat) || double.IsNaN(lon) || lat is < -90 or > 90 || lon is < -180 or > 180)
        {
            RpcErrors.RpcErrors400.GeoPointInvalid.ThrowRpcError();
        }

        var existing = await Locations.Find(p => p.Id == userId).FirstOrDefaultAsync();
        int expiresAt;
        if (!selfExpires.HasValue)
        {
            expiresAt = existing?.ExpiresAt ?? 0;
        }
        else if (selfExpires.Value <= 0)
        {
            expiresAt = 0;
        }
        else if (selfExpires.Value == int.MaxValue)
        {
            expiresAt = int.MaxValue;
        }
        else
        {
            var computed = (long)now + selfExpires.Value;
            expiresAt = computed >= int.MaxValue ? int.MaxValue : (int)computed;
        }

        var doc = new UserLocationDocument
        {
            Id = userId,
            UserId = userId,
            Lat = lat,
            Long = lon,
            ExpiresAt = expiresAt,
            UpdatedAt = now
        };

        await Locations.ReplaceOneAsync(
            Builders<UserLocationDocument>.Filter.Eq(p => p.Id, userId),
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<List<NearbyUserResult>> FindNearbyUsersAsync(
        long selfUserId,
        double lat,
        double lon,
        int now,
        int maxDistanceMeters = 12_000)
    {
        var filter = Builders<UserLocationDocument>.Filter.And(
            Builders<UserLocationDocument>.Filter.Ne(p => p.UserId, selfUserId),
            Builders<UserLocationDocument>.Filter.Gt(p => p.ExpiresAt, now));

        var docs = await Locations.Find(filter).Limit(100).ToListAsync();
        var results = new List<NearbyUserResult>();
        foreach (var doc in docs)
        {
            var dist = ComputeDistanceMeters(lat, lon, doc.Lat, doc.Long);
            if (dist <= maxDistanceMeters)
            {
                results.Add(new NearbyUserResult(doc.UserId, dist, doc.ExpiresAt));
            }
        }

        results.Sort((a, b) => a.DistanceMeters.CompareTo(b.DistanceMeters));
        return results;
    }

    public async Task<List<NearbyGeoChannelResult>> FindNearbyGeoChannelsAsync(
        double lat,
        double lon,
        int maxDistanceMeters = 12_000)
    {
        var channelsCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-channelreadmodel");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Ne("GeoPoint", BsonNull.Value),
            Builders<BsonDocument>.Filter.Exists("GeoPoint", true),
            Builders<BsonDocument>.Filter.Ne("IsDeleted", true),
            Builders<BsonDocument>.Filter.Ne("Broadcast", true));

        var docs = await channelsCol.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("ChannelId").Include("GeoPoint"))
            .Limit(100)
            .ToListAsync();

        var results = new List<NearbyGeoChannelResult>();
        foreach (var doc in docs)
        {
            if (!doc.TryGetValue("ChannelId", out var chIdVal) || !chIdVal.IsNumeric)
            {
                continue;
            }

            if (!doc.TryGetValue("GeoPoint", out var gpVal) || gpVal is not BsonDocument gpDoc)
            {
                continue;
            }

            if (!gpDoc.TryGetValue("Lat", out var latVal) || !gpDoc.TryGetValue("Long", out var lonVal))
            {
                continue;
            }

            var dist = ComputeDistanceMeters(lat, lon, latVal.ToDouble(), lonVal.ToDouble());
            if (dist <= maxDistanceMeters)
            {
                results.Add(new NearbyGeoChannelResult(chIdVal.ToInt64(), dist));
            }
        }

        results.Sort((a, b) => a.DistanceMeters.CompareTo(b.DistanceMeters));
        return results;
    }

    public async Task<int?> TryGetContactDistanceMetersAsync(long advertisingUserId, long contactingUserId, int now)
    {
        var docs = await Locations
            .Find(Builders<UserLocationDocument>.Filter.In(p => p.Id, [advertisingUserId, contactingUserId]))
            .ToListAsync();

        var advertised = docs.FirstOrDefault(p => p.UserId == advertisingUserId);
        var contacting = docs.FirstOrDefault(p => p.UserId == contactingUserId);
        if (advertised == null || contacting == null)
        {
            return null;
        }

        if (advertised.ExpiresAt <= now)
        {
            return null;
        }

        if (now - contacting.UpdatedAt > ContactingLocationFreshnessSeconds)
        {
            return null;
        }

        var dist = ComputeDistanceMeters(advertised.Lat, advertised.Long, contacting.Lat, contacting.Long);
        return dist <= 12_000 ? dist : null;
    }

    public static int ComputeDistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadiusMeters = 6_371_000.0;
        var dLat = DegreesToRadians(lat2 - lat1);
        var dLon = DegreesToRadians(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(DegreesToRadians(lat1)) * Math.Cos(DegreesToRadians(lat2)) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        var meters = (int)Math.Round(earthRadiusMeters * c);
        return Math.Max(0, meters);
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;
}
