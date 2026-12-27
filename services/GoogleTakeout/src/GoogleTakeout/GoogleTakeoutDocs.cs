namespace Multiplex.Sites.GoogleTakeout;

/// <summary>
/// Every description the Google Takeout MCP tools and client methods show. A host defines no description text of its own
/// (#305).
/// </summary>
public static class GoogleTakeoutDocs
{
    /// <summary>Said by every tool, as the service's Beta stage requires.</summary>
    private const string Unproven =
        " Beta: unproven until the owner signs in once; Google may change these calls without notice.";

    private const string WhatAnExportHas =
        "exportId, status (in_progress, ready, canceled, expired or unknown), progressPercent while it runs, when it was made, " +
        "finished and expires (UTC), linkByEmail (false when Google delivers the files another way, such as to a storage service), total bytes, its " +
        "products with their bytes, and its files with their bytes and downloads used out of maxDownloads. unknown means that it " +
        "ended without a file to download here. A file with isReport true is " +
        "Google's own small report, not the person's data";

    /// <summary>What no tool can do, so an assistant does not promise it.</summary>
    private const string Download =
        " To download the files, give the person manageUrl: only they can, because Google first asks them to confirm " +
        "with their passkey or password.";

    // ---- MCP tools ----

    public const string ListProducts =
        "Lists the Google products whose data the signed-in person can export with Google Takeout, such as Google Photos, Gmail " +
        "and Drive: productId, name and whether Takeout selects it by default. With a productId it lists that product's own " +
        "parts instead, such as Google Photos albums or calendars: choiceId and name; an empty list means the product is " +
        "exported whole. complete false means that Google was still preparing the parts: ask again. Read-only." + Unproven;

    public const string ListExports =
        "Lists the signed-in person's Google Takeout exports of about the last 30 days, newest first. Each one has its " +
        WhatAnExportHas + ". It also lists the exports Google repeats by itself (schedules), with the date " +
        "Google shows for each." + Download + " Read-only." + Unproven;

    public const string GetExport =
        "Gets one of the signed-in person's Google Takeout exports by exportId, from googletakeout_list_exports: its " +
        WhatAnExportHas + ". Use it to follow an export; a large one can take hours or days." + Download +
        " An unknown exportId is an error. Read-only." + Unproven;

    public const string CancelExport =
        "Cancels one of the signed-in person's Google Takeout exports that is still in progress, by exportId from " +
        "googletakeout_list_exports. A canceled export cannot be resumed: the person must start it again. It cannot cancel a " +
        "schedule, and an export that has already ended is an error. Two-step: the first call (no confirm_token) changes nothing " +
        "and returns the export and a confirm_token; show it to the person, and only if they agree call again with the " +
        "confirm_token. That call returns canceled and the export as Google then shows it; canceled false, with a note, means " +
        "that it is not canceled, or not yet. If an error says that the cancellation may have reached Google, read the export with " +
        "googletakeout_get_export before anything else." + Unproven;

    public const string CreateExport =
        "Starts one Google Takeout export of the products you name, once, as .zip files. Google emails the signed-in person a " +
        "link when it is ready, which can take hours or days. Each product is exported whole; it cannot take only some albums " +
        "or folders, repeat an export, or send it to Drive, Dropbox or another service. Only for an export that the person " +
        "asked for. Two-step: the first call (no confirm_token) changes nothing and returns the products and a confirm_token; " +
        "show them to the person, and only if they agree call again with the confirm_token. That call sends a notice to the " +
        "server owner's phone, starts the export in Google's own page, which can take a minute or two, and returns started, the export and manageUrl; " +
        "follow it with googletakeout_get_export. If an error says that the export may have started, use " +
        "googletakeout_list_exports before anything else." + Download + Unproven;

    public const string ProductIds =
        "The ids of the products to export, from googletakeout_list_products, such as [\"photos\"]. There is no \"everything\".";

    public const string FileSizeGb =
        "The largest size of one .zip file, in GB: 1, 2, 4, 10 or 50. Google splits a larger export into several files. Default 50.";

    public const string CreateConfirmToken =
        "Leave empty on the first call: nothing starts and you get the products plus a confirm_token. Show them to the person; " +
        "only if they agree, call again with the same productIds and fileSizeGb and that confirm_token (valid 5 minutes).";

    public const string ProductId =
        "A product's id from this tool, such as photos, to list its parts. Leave out to list the products.";

    public const string ExportId = "The export's id, from googletakeout_list_exports.";

    public const string ConfirmToken =
        "Leave empty on the first call: nothing changes and you get the export plus a confirm_token. Show the export to the " +
        "person; only if they agree, call again with the same exportId and that confirm_token (valid 5 minutes).";

    // ---- Client methods ----

    public const string ClientListProducts = "Lists the products whose data the session's account can export.";

    public const string ClientListChoices = "Lists the parts of one product that can be exported on their own, such as Google Photos albums.";

    public const string ClientListExports = "Lists the session's exports of about the last 30 days, and its schedules.";

    public const string ClientGetExport = "Gets one of the session's exports by its id. An unknown id is a not-found error.";

    public const string ClientCancelExport = "Cancels one of the session's exports that is still in progress.";
}
