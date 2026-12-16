using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Catalogo.Api;
using Jellyfin.Plugin.Catalogo.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Catalogo.Tests;

public class RecommendationTests
{
    [Fact]
    public async Task Store_UpsertBatch_DeduplicatesUpdatesNoteAndPersists()
    {
        var path = NewPath();
        try
        {
            var store = new RecommendationStore(path, NullLogger<RecommendationStore>.Instance);
            var sender = Guid.NewGuid();
            var recipientA = Guid.NewGuid();
            var recipientB = Guid.NewGuid();
            var itemId = Guid.NewGuid();

            var created = await store.UpsertBatchAsync(
                sender,
                new[] { recipientA, recipientB, recipientA, sender },
                itemId,
                "  Imprescindible  ");

            Assert.Equal(2, created.Count);
            Assert.All(created, r =>
            {
                Assert.Equal(sender, r.FromUserId);
                Assert.Equal(itemId, r.ItemId);
                Assert.Equal("Imprescindible", r.Note);
                Assert.Equal(RecommendationStatus.Unread, r.Status);
            });

            var firstIdA = created.Single(r => r.ToUserId == recipientA).Id;
            var (found, forbidden, readRecord) = await store.MarkReadAsync(firstIdA, recipientA);
            Assert.True(found);
            Assert.False(forbidden);
            Assert.Equal(RecommendationStatus.Seen, readRecord!.Status);
            Assert.False(string.IsNullOrWhiteSpace(readRecord.ReadAtUtc));

            // Re-recomendar actualiza la nota y vuelve a marcarla como no leída sin duplicar.
            var updated = await store.UpsertBatchAsync(
                sender,
                new[] { recipientA },
                itemId,
                "La segunda parte también");
            var single = Assert.Single(updated);
            Assert.Equal(firstIdA, single.Id);
            Assert.Equal("La segunda parte también", single.Note);
            Assert.Equal(RecommendationStatus.Unread, single.Status);
            Assert.Null(single.ReadAtUtc);

            var reloaded = new RecommendationStore(path, NullLogger<RecommendationStore>.Instance);
            var inboxA = await reloaded.GetInboxAsync(recipientA);
            var inboxB = await reloaded.GetInboxAsync(recipientB);
            Assert.Single(inboxA);
            Assert.Single(inboxB);
            Assert.Equal("La segunda parte también", inboxA[0].Note);
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task Store_CorruptFile_StartsEmptyAndRepairsOnWrite()
    {
        var path = NewPath();
        try
        {
            await File.WriteAllTextAsync(path, "{ invalid json");
            var store = new RecommendationStore(path, NullLogger<RecommendationStore>.Instance);

            var empty = await store.GetInboxAsync(Guid.NewGuid());
            Assert.Empty(empty);

            var sender = Guid.NewGuid();
            var recipient = Guid.NewGuid();
            var created = await store.UpsertBatchAsync(sender, new[] { recipient }, Guid.NewGuid(), "Hola");
            Assert.Single(created);
            Assert.Single(await store.GetInboxAsync(recipient));
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public void Capabilities_IncludesRecommendationsFeature()
    {
        var (controller, _, _, _) = CreateController(Array.Empty<User>(), Array.Empty<BaseItem>());
        var result = Assert.IsType<OkObjectResult>(controller.Capabilities());
        var json = ToJson(result.Value);
        Assert.Equal(1, json.GetProperty("api_version").GetInt32());
        var features = json.GetProperty("features")
            .EnumerateArray()
            .Select(f => f.GetString())
            .ToList();
        Assert.Contains("recommendations", features);
    }

    [Fact]
    public void GetRecommendationTargets_ExcludesCurrentAndDisabledUsers()
    {
        var me = CreateUser("Carlos");
        var ana = CreateUser("Ana");
        var disabled = CreateUser("Inactivo", disabled: true);
        var (controller, _, _, path) = CreateController(new[] { me, ana, disabled }, Array.Empty<BaseItem>(), me.Id);
        try
        {
            var ok = Assert.IsType<OkObjectResult>(controller.GetRecommendationTargets());
            var json = ToJson(ok.Value);
            var users = json.GetProperty("users").EnumerateArray().ToList();
            var single = Assert.Single(users);
            Assert.Equal(ana.Id.ToString(), single.GetProperty("id").GetString());
            Assert.Equal("Ana", single.GetProperty("name").GetString());
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task CreateAndReadInbox_SupportsMultipleRecipientsAndEnforcesFolderAccess()
    {
        var folderMovies = new Folder { Id = Guid.NewGuid(), Name = "Películas" };
        var folderRestricted = new Folder { Id = Guid.NewGuid(), Name = "Privado" };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dune", ProductionYear = 2021 };

        var sender = CreateUser("Carlos", enableAllFolders: true);
        var recipientAllowed = CreateUser("Ana", enableAllFolders: false, enabledFolderIds: new[] { folderMovies.Id });
        var recipientRestricted = CreateUser("Luis", enableAllFolders: false, enabledFolderIds: new[] { folderRestricted.Id });
        var disabledUser = CreateUser("Bloqueado", disabled: true);

        var folderMap = new Dictionary<Guid, List<Folder>>
        {
            [movie.Id] = new() { folderMovies }
        };

        var (controller, _, _, path) = CreateController(
            new[] { sender, recipientAllowed, recipientRestricted, disabledUser },
            new BaseItem[] { movie },
            sender.Id,
            folderMap);
        try
        {
            var postResult = Assert.IsType<OkObjectResult>(
                await controller.CreateRecommendation(new RecommendationCreateInput
                {
                    ToUserIds = new[] { recipientAllowed.Id, recipientRestricted.Id, disabledUser.Id, sender.Id },
                    ItemId = movie.Id,
                    Note = "Peliculón"
                }));

            var postJson = ToJson(postResult.Value);
            var created = postJson.GetProperty("recommendations").EnumerateArray().ToList();
            var single = Assert.Single(created);
            Assert.Equal(recipientAllowed.Id.ToString(), single.GetProperty("to_user_id").GetString());
            Assert.Equal("Carlos", single.GetProperty("from_user_name").GetString());
            Assert.Equal("Dune", single.GetProperty("item_name").GetString());
            Assert.Equal("Peliculón", single.GetProperty("note").GetString());

            var skipped = postJson.GetProperty("skipped").EnumerateArray()
                .ToDictionary(
                    x => x.GetProperty("user_id").GetString()!,
                    x => x.GetProperty("reason").GetString()!);
            Assert.Equal("item_not_accessible", skipped[recipientRestricted.Id.ToString()]);
            Assert.Equal("user_disabled", skipped[disabledUser.Id.ToString()]);
            Assert.Equal("self_or_invalid", skipped[sender.Id.ToString()]);

            // Cambiar usuario autenticado a recipientAllowed y consultar su Inbox.
            SetUser(controller, recipientAllowed.Id);
            var inboxOk = Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox());
            var inboxJson = ToJson(inboxOk.Value);
            Assert.Equal(1, inboxJson.GetProperty("unread_count").GetInt32());
            var inboxItem = Assert.Single(inboxJson.GetProperty("items").EnumerateArray().ToList());
            var recId = Guid.Parse(inboxItem.GetProperty("id").GetString()!);

            // Otro usuario no puede marcar como leída ni eliminar la recomendación.
            SetUser(controller, recipientRestricted.Id);
            var forbiddenRead = Assert.IsType<ObjectResult>(await controller.MarkRecommendationRead(recId));
            Assert.Equal(403, forbiddenRead.StatusCode);
            var forbiddenDelete = Assert.IsType<ObjectResult>(await controller.DeleteRecommendation(recId));
            Assert.Equal(403, forbiddenDelete.StatusCode);

            // recipientAllowed la marca como leída -> unread_count baja a 0.
            SetUser(controller, recipientAllowed.Id);
            var readOk = Assert.IsType<OkObjectResult>(await controller.MarkRecommendationRead(recId));
            Assert.Equal(RecommendationStatus.Seen, ToJson(readOk.Value).GetProperty("status").GetString());

            var inboxAfterRead = ToJson(Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox()).Value);
            Assert.Equal(0, inboxAfterRead.GetProperty("unread_count").GetInt32());

            // Y la elimina de su bandeja.
            var deleteOk = Assert.IsType<OkObjectResult>(await controller.DeleteRecommendation(recId));
            Assert.True(ToJson(deleteOk.Value).GetProperty("deleted").GetBoolean());
            var inboxAfterDelete = ToJson(Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox()).Value);
            Assert.Empty(inboxAfterDelete.GetProperty("items").EnumerateArray().ToList());
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task CreateRecommendation_Returns403WhenSingleTargetHasNoAccess()
    {
        var folderMovies = new Folder { Id = Guid.NewGuid(), Name = "Películas" };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Privada" };
        var sender = CreateUser("Carlos", enableAllFolders: true);
        var target = CreateUser("Ana", enableAllFolders: false, enabledFolderIds: Array.Empty<Guid>());
        var folderMap = new Dictionary<Guid, List<Folder>> { [movie.Id] = new() { folderMovies } };

        var (controller, _, _, path) = CreateController(
            new[] { sender, target },
            new BaseItem[] { movie },
            sender.Id,
            folderMap);
        try
        {
            var result = Assert.IsType<ObjectResult>(
                await controller.CreateRecommendation(new RecommendationCreateInput
                {
                    ToUserId = target.Id,
                    ItemId = movie.Id
                }));

            Assert.Equal(403, result.StatusCode);
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task GetInbox_HidesDeletedItems()
    {
        var sender = CreateUser("Carlos");
        var recipient = CreateUser("Ana");
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Temporal" };
        var items = new List<BaseItem> { movie };

        var (controller, _, _, path) = CreateController(
            new[] { sender, recipient },
            items,
            sender.Id);
        try
        {
            Assert.IsType<OkObjectResult>(
                await controller.CreateRecommendation(new RecommendationCreateInput
                {
                    ToUserId = recipient.Id,
                    ItemId = movie.Id
                }));

            items.Clear();
            SetUser(controller, recipient.Id);
            var inbox = ToJson(Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox()).Value);
            Assert.Equal(0, inbox.GetProperty("unread_count").GetInt32());
            Assert.Empty(inbox.GetProperty("items").EnumerateArray().ToList());
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task MarkNotified_UpdatesUnnotifiedCountOnlyForRecipient()
    {
        var sender = CreateUser("Carlos");
        var ana = CreateUser("Ana");
        var luis = CreateUser("Luis");
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Arrival" };

        var (controller, _, _, path) = CreateController(
            new[] { sender, ana, luis },
            new BaseItem[] { movie },
            sender.Id);
        try
        {
            var post = ToJson(Assert.IsType<OkObjectResult>(
                await controller.CreateRecommendation(new RecommendationCreateInput
                {
                    ToUserIds = new[] { ana.Id, luis.Id },
                    ItemId = movie.Id
                })).Value);
            var recs = post.GetProperty("recommendations").EnumerateArray().ToList();
            var anaRecId = Guid.Parse(recs.Single(r => r.GetProperty("to_user_id").GetString() == ana.Id.ToString())
                .GetProperty("id").GetString()!);
            var luisRecId = Guid.Parse(recs.Single(r => r.GetProperty("to_user_id").GetString() == luis.Id.ToString())
                .GetProperty("id").GetString()!);

            SetUser(controller, ana.Id);
            var before = ToJson(Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox()).Value);
            Assert.Equal(1, before.GetProperty("unnotified_count").GetInt32());

            // Intentar marcar la de Ana y la de Luis siendo Ana -> solo debe actualizar la suya (1).
            var notified = ToJson(Assert.IsType<OkObjectResult>(
                await controller.MarkRecommendationsNotified(new RecommendationIdsInput
                {
                    Ids = new[] { anaRecId, luisRecId }
                })).Value);
            Assert.Equal(1, notified.GetProperty("updated").GetInt32());

            var after = ToJson(Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox()).Value);
            Assert.Equal(0, after.GetProperty("unnotified_count").GetInt32());
            Assert.Equal(1, after.GetProperty("unread_count").GetInt32());
            Assert.True(after.GetProperty("items").EnumerateArray().First().GetProperty("is_notified").GetBoolean());

            SetUser(controller, luis.Id);
            var luisInbox = ToJson(Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox()).Value);
            Assert.Equal(1, luisInbox.GetProperty("unnotified_count").GetInt32());
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task GetInbox_HidesWatchedOrStartedItems()
    {
        var sender = CreateUser("Carlos");
        var recipient = CreateUser("Ana");
        var unseen = new Movie { Id = Guid.NewGuid(), Name = "Pendiente" };
        var watched = new Movie { Id = Guid.NewGuid(), Name = "Vista" };
        var started = new Movie { Id = Guid.NewGuid(), Name = "Empezada" };

        var userDataMap = new Dictionary<(Guid UserId, Guid ItemId), UserItemDataDto>
        {
            [(recipient.Id, watched.Id)] = new UserItemDataDto { Key = "", Played = true },
            [(recipient.Id, started.Id)] = new UserItemDataDto { Key = "", PlaybackPositionTicks = 120_000_000 }
        };

        var (controller, _, _, path) = CreateController(
            new[] { sender, recipient },
            new BaseItem[] { unseen, watched, started },
            sender.Id,
            userDataMap: userDataMap);
        try
        {
            foreach (var movie in new[] { unseen, watched, started })
            {
                Assert.IsType<OkObjectResult>(
                    await controller.CreateRecommendation(new RecommendationCreateInput
                    {
                        ToUserId = recipient.Id,
                        ItemId = movie.Id
                    }));
            }

            SetUser(controller, recipient.Id);
            var inbox = ToJson(Assert.IsType<OkObjectResult>(await controller.GetRecommendationsInbox()).Value);
            Assert.Equal(1, inbox.GetProperty("unread_count").GetInt32());
            Assert.Equal(1, inbox.GetProperty("unnotified_count").GetInt32());
            var visible = Assert.Single(inbox.GetProperty("items").EnumerateArray().ToList());
            Assert.Equal(unseen.Id.ToString(), visible.GetProperty("item_id").GetString());
        }
        finally
        {
            Delete(path);
        }
    }

    private static (CatalogoController Controller, RecommendationStore Store, IUserManager UserManager, string Path) CreateController(
        IEnumerable<User> users,
        IList<BaseItem> items,
        Guid? authenticatedUserId = null,
        Dictionary<Guid, List<Folder>>? collectionFolders = null,
        Dictionary<(Guid UserId, Guid ItemId), UserItemDataDto>? userDataMap = null)
    {
        var userList = users.ToList();
        var path = NewPath();
        var store = new RecommendationStore(path, NullLogger<RecommendationStore>.Instance);
        var library = DispatchProxy.Create<ILibraryManager, MedusaContractTests.LibraryManagerProxy>();
        ((MedusaContractTests.LibraryManagerProxy)(object)library).Handler = (method, args) =>
        {
            if (method.Name == nameof(ILibraryManager.GetItemById) && args is [Guid id])
            {
                return items.FirstOrDefault(i => i.Id == id);
            }

            if (method.Name == nameof(ILibraryManager.GetCollectionFolders) && args is [BaseItem item])
            {
                return collectionFolders is not null && collectionFolders.TryGetValue(item.Id, out var folders)
                    ? folders
                    : new List<Folder>();
            }

            throw new NotSupportedException(method.Name);
        };

        var userManager = DispatchProxy.Create<IUserManager, UserManagerProxy>();
        ((UserManagerProxy)(object)userManager).Handler = (method, args) =>
        {
            if (method.Name == nameof(IUserManager.GetUsers))
            {
                return userList;
            }

            if (method.Name == nameof(IUserManager.GetUserById) && args is [Guid userId])
            {
                return userList.FirstOrDefault(u => u.Id == userId);
            }

            throw new NotSupportedException(method.Name);
        };

        var userDataManager = DispatchProxy.Create<IUserDataManager, UserDataManagerProxy>();
        ((UserDataManagerProxy)(object)userDataManager).Handler = (method, args) =>
        {
            if (method.Name == nameof(IUserDataManager.GetUserDataDto)
                && args is [BaseItem item, User user])
            {
                return userDataMap is not null
                    && userDataMap.TryGetValue((user.Id, item.Id), out var dto)
                        ? dto
                        : new UserItemDataDto { Key = "" };
            }

            throw new NotSupportedException(method.Name);
        };

        var proxy = new CatalogoProxyClient(new HttpClient());
        var controller = new CatalogoController(
            library,
            proxy,
            NullLogger<CatalogoController>.Instance,
            recommendations: store,
            userManager: userManager,
            userDataManager: userDataManager);

        if (authenticatedUserId.HasValue)
        {
            SetUser(controller, authenticatedUserId.Value);
        }

        return (controller, store, userManager, path);
    }

    private static void SetUser(CatalogoController controller, Guid userId)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim("Jellyfin-UserId", userId.ToString())
                }))
            }
        };
    }

    private static User CreateUser(
        string username,
        bool disabled = false,
        bool enableAllFolders = true,
        Guid[]? enabledFolderIds = null)
    {
        var user = new User(username, "default", "default")
        {
            Id = Guid.NewGuid()
        };
        user.AddDefaultPermissions();
        user.AddDefaultPreferences();
        user.SetPermission(PermissionKind.IsDisabled, disabled);
        user.SetPermission(PermissionKind.EnableAllFolders, enableAllFolders);
        if (enabledFolderIds is not null)
        {
            user.SetPreference(PreferenceKind.EnabledFolders, enabledFolderIds);
        }

        return user;
    }

    private static JsonElement ToJson(object? value)
    {
        Assert.NotNull(value);
        return JsonSerializer.SerializeToElement(value, value!.GetType());
    }

    private static string NewPath()
        => Path.Combine(Path.GetTempPath(), $"medusa-rec-test-{Guid.NewGuid():N}.json");

    private static void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public class UserManagerProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler?.Invoke(targetMethod!, args);
    }

    public class UserDataManagerProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler?.Invoke(targetMethod!, args);
    }
}
