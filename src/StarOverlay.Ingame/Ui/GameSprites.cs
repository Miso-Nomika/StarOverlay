using System;
using TMPro;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// The emoji of the game's chat: a chat text carries them as "&lt;sprite=2&gt;" (the picture number in a TextMeshPro sprite asset). The chat window of the game draws them with its own sprite asset; this finds that asset
/// so that our chat texts draw the same pictures. Until it is found (or when the game has none) the tag is shown as plain letters, as before.
/// </summary>
static class GameSprites
{
    static TMP_SpriteAsset _asset;
    static float _nextLook;

    /// <summary>Raised when the asset was found, so the chat window draws its lines again.</summary>
    internal static int Version;

    internal static TMP_SpriteAsset Asset => _asset;

    internal static bool Ready => _asset != null;

    /// <summary>
    /// Looks for the asset (at most once in five seconds, and only while a chat line carries a sprite tag). The asset is the game's "emoji" asset (the key hints use another one, "shortcut"); else the asset of a text under the chat window that is not the key icons; else the default one.
    /// </summary>
    internal static void Find()
    {
        if (_asset != null || Time.realtimeSinceStartup < _nextLook) return;
        _nextLook = Time.realtimeSinceStartup + 5f;
        try
        {
            string source = null;
            var chat = GameChatUi.FindChat();
            // the game has an asset called "emoji" (the other one it loads is "shortcut", the key icons of the key hints): that is the chat's
            foreach (var asset in Resources.FindObjectsOfTypeAll<TMP_SpriteAsset>())
            {
                if (!asset.name.ToLowerInvariant().Contains("emoji")) continue;
                _asset = asset;
                source = "a loaded asset named like emoji";
                break;
            }

            // else an asset of a text under the chat window (not the key icons)
            if (_asset == null && chat != null)
            {
                foreach (var text in chat.GetComponentsInChildren<TMP_Text>(true))
                {
                    if (text == null || text.spriteAsset == null || text.spriteAsset.name.ToLowerInvariant().Contains("shortcut")) continue;
                    _asset = text.spriteAsset;
                    source = "a text of the game's chat: " + text.name;
                    break;
                }
            }

            if (_asset == null && TMP_Settings.defaultSpriteAsset != null)
            {
                _asset = TMP_Settings.defaultSpriteAsset;
                source = "the default sprite asset";
            }

#if DEV_TOOLS
            StickerCache.Diag($"sprite: chat window found {chat != null}; the loaded sprite assets: {string.Join(", ", System.Linq.Enumerable.Select(Resources.FindObjectsOfTypeAll<TMP_SpriteAsset>(), a => a.name + "(" + a.spriteCharacterTable.Count + ")"))}{(char)10}");
            StickerCache.Diag(_asset != null
                ? $"sprite: the chat emoji asset is {_asset.name} ({source}){(char)10}"
                : $"sprite: no sprite asset found{(char)10}");
#endif
            if (_asset != null) Version++;
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("game sprites: " + e.Message);
        }
    }
}
