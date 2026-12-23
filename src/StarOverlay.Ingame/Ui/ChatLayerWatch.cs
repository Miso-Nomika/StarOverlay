using System;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// Sits on the game's screen layer that holds its chat (UILayerMain). Unity tells it when a screen is put into that layer, which is when the game makes its
/// chat anew (after a full screen, a loading screen, a death): the new chat is taken at once, in that frame, so its own list and bubbles are hidden before
/// they are ever drawn. Nothing runs between those moments.
/// </summary>
public class ChatLayerWatch : MonoBehaviour
{
    public ChatLayerWatch(IntPtr pointer) : base(pointer)
    {
    }

    void OnTransformChildrenChanged()
    {
        try
        {
            GameChatUi.LayerChanged(transform);
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("chat layer: " + e.Message);
        }
    }
}
