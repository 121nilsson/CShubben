using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Notifications;

namespace Cshubben.Services;

/// <summary>The notifications that were shown, for the Notifications page and its badge. In memory only in the demo (with a few samples).</summary>
static class NotificationHistory
{
    private static readonly Lazy<NotificationHistoryStore> Lazy = new(Create);

    public static NotificationHistoryStore Store => Lazy.Value;

    private static NotificationHistoryStore Create()
    {
        if (!AppOptions.Demo) return new NotificationHistoryStore(NotificationHistoryStore.DefaultPath(AppPaths.DataDirectory));

        var store = new NotificationHistoryStore(null);
        var now = DateTimeOffset.UtcNow;
        store.Add(new ToastMessage("CI failed: acme/api #412", "Add idempotency keys to payment endpoints", "https://github.com/acme/api/pull/412", false, 1, NotificationKind.CiFailed), now.AddHours(-30));
        store.Add(new ToastMessage("Review requested: acme/web #877", "maja - Checkout: fix focus trap in address dialog", "https://github.com/acme/web/pull/877", false, 1, NotificationKind.ReviewRequested), now.AddHours(-5));
        store.Add(new ToastMessage("Main is red: acme/api", "main is red: CI", null, false, 1, NotificationKind.MainRed), now.AddMinutes(-50));
        store.Add(new ToastMessage("New error in binders-api", "InvalidOperationException · DocumentListMapper.cs:42\n7 times, first 40 min ago, not seen in the 14 days before", "cshubben://errors/binders-api", false, 1, NotificationKind.NewError), now.AddMinutes(-38));
        store.Add(new ToastMessage("Errors spiking: binders-api", "181 / h now, 9× the usual rate", "cshubben://errors/binders-api", false, 1, NotificationKind.ErrorSpike), now.AddMinutes(-20));
        return store;
    }
}
