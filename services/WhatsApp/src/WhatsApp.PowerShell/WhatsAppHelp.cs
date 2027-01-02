using Multiplex.PowerShell;

namespace Multiplex.Sites.WhatsApp.PowerShell;

/// <summary>The module's MAML help: the commands' own descriptions (from <see cref="WhatsAppDocs"/>) and these examples.</summary>
public static class WhatsAppHelp
{
    public static string FileName => MamlHelp.FileName(typeof(WhatsAppHelp).Assembly);

    public static readonly IReadOnlyDictionary<string, (string Code, string Remarks)[]> Examples = new Dictionary<string, (string, string)[]>
    {
        ["Connect-WhatsApp"] = [("Connect-WhatsApp", "Shows WhatsApp's QR code in a browser window, and ends when you scanned it.")],
        ["Disconnect-WhatsApp"] = [("Disconnect-WhatsApp", "Removes the sign-in from this computer.")],
        ["Get-WhatsAppChat"] = [("Get-WhatsAppChat -First 10", "The ten chats with the newest activity."),
            ("Get-WhatsAppChat family", "Every chat with family in its name."),
            ("Get-WhatsAppChat -Unread", "The chats with something unread.")],
        ["Get-WhatsAppMessage"] = [("Get-WhatsAppMessage 'Hiking club' -First 50", "The newest 50 messages of one chat."),
            ("Get-WhatsAppChat -Unread | Get-WhatsAppMessage -First 10", "The newest ten messages of every chat with something unread.")],
        ["Find-WhatsAppMessage"] = [("Find-WhatsAppMessage 'dinner reservation'", "The newest 50 messages, in all chats, with both words."),
            ("Find-WhatsAppMessage passport -ChatName 'Hiking club'", "Searches one chat only.")],
        ["Save-WhatsAppMedia"] = [("Get-WhatsAppMessage 'Hiking club' | Where-Object MimeType | Save-WhatsAppMedia -OutputPath ./photos", "Saves the photos, videos, voice messages and files of the newest 30 messages in the existing folder photos.")],
        ["Send-WhatsAppMessage"] = [("Send-WhatsAppMessage 'Hiking club' 'I will be there at 9.'", "Shows the chat and the text, and sends after you confirm."),
            ("Send-WhatsAppMessage -ChatId 15555550100@c.us -Text Hello -WhatIf", "Shows what would be sent, and sends nothing.")],
    };

    public static string Generate() => MamlHelp.Generate(typeof(WhatsAppHelp).Assembly, Examples);
}
