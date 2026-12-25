namespace SdlVulkan.Renderer;

/// <summary>What a mesh has beyond the edges of a picture on it (<see cref="VkTexture.CreateTiled"/>).</summary>
public enum PictureBeyond
{
    /// <summary>The picture again, and again.</summary>
    Again,

    /// <summary>The same, every other one its mirror image.</summary>
    Mirrored,

    /// <summary>The picture's edge, drawn on.</summary>
    Edge,
}
