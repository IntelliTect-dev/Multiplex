namespace Multiplex.Sites.WhatsApp;

/// <summary>What was asked for cannot be done as asked: a bad value, a file that is gone or too large. Nothing was sent.</summary>
public sealed class WhatsAppInputException(string message) : SiteException(message);

/// <summary>The browser is linked to no WhatsApp account any more.</summary>
public sealed class WhatsAppSignedOutException(string message = "WhatsApp is not signed in.") : SiteException(message);

/// <summary>The message was handed to WhatsApp, and whether it was sent is unknown.</summary>
public sealed class WhatsAppSendUncheckedException() : SiteException(
    "The message may or may not have been sent: WhatsApp did not confirm it. Read the chat and look at the message's status before you send it again, so that it does not go out twice.");
