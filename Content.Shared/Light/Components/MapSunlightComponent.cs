// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.GameStates;

namespace Content.Shared.Light.Components;

/// <summary>Direct sunlight settings replicated with the map entity, including to clients joining mid-round.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MapSunlightComponent : Component
{
    [DataField, AutoNetworkedField]
    public bool Enabled = true;

    /// <summary>Bearing toward the star. Light travels and shadows extend in the opposite direction.</summary>
    [DataField, AutoNetworkedField]
    public Angle StarBearing = Angle.FromDegrees(45);

    /// <summary>RGB controls the tint and alpha controls how strongly direct sunlight blends into the light buffer.</summary>
    [DataField, AutoNetworkedField]
    public Color Color = Color.FromHex("#FFDC82").WithAlpha(0.8f);
}
