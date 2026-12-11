using System;
using Panda.ZGame;

namespace StarOverlay.Ingame.Skills;

/// <summary>What "연속 입력" (HeldSkillRepeater) and "전투 개선" (CombatForms) both read from the game: the player's own entity and the skill id of a skill's data.</summary>
static class SkillGame
{
    static System.Reflection.PropertyInfo _rowProperty;
    static System.Reflection.PropertyInfo _idProperty;

    /// <summary>The player's own entity (null when it cannot be read).</summary>
    internal static PlayerEnt Player()
    {
        try
        {
            return StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Whether the entity is the player's own character (false when it cannot be read). For a component of the game, pass its Host.</summary>
    internal static bool IsPlayer(ZEntity entity)
    {
        try
        {
            var player = Player();
            return entity != null && player != null && entity.Pointer == player.Pointer;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The skill id in the data of a skill (its table row), 0 when it cannot be read.</summary>
    internal static int RowId(SkillControlData data)
    {
        try
        {
            _rowProperty ??= typeof(SkillControlData).GetProperty("SkillRow");
            var row = _rowProperty?.GetValue(data);
            if (row == null) return 0;
            _idProperty ??= row.GetType().GetProperty("Id");
            return _idProperty?.GetValue(row) is int id ? id : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
