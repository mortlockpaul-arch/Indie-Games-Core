using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using XNAnimation.Effects;

internal static class XNAnimationRuntimeTest
{
    public static void Run(GraphicsDevice device)
    {
        Console.WriteLine("=== XNAnimation embedded shader runtime test ===");
        using var effect = new SkinnedModelBasicEffect(device);
        effect.World = Matrix.CreateTranslation(1f, 2f, 3f);
        effect.View = Matrix.CreateLookAt(new Vector3(0, 0, 8), Vector3.Zero, Vector3.Up);
        effect.Projection = Matrix.CreatePerspectiveFieldOfView(MathHelper.PiOver4, 4f / 3f, 0.1f, 100f);
        var bones = new Matrix[SkinnedModelBasicEffect.MaxSupportedBones];
        for (int i = 0; i < bones.Length; i++) bones[i] = Matrix.Identity;
        bones[0] = Matrix.CreateTranslation(0.25f, 0f, 0f);
        effect.Bones = bones;
        effect.Material.DiffuseColor = new Vector3(0.3f, 0.6f, 0.9f);
        effect.Material.SpecularPower = 24f;
        effect.AmbientLightColor = new Vector3(0.1f, 0.2f, 0.3f);
        effect.PointLights[0].Position = new Vector3(2f, 3f, 4f);
        effect.PointLights[0].Color = Vector3.One;
        effect.LightEnabled = true;
        effect.EnabledLights = EnabledLights.One;
        effect.NormalMapEnabled = false;
        if (effect.CurrentTechnique.Name != "AnimatedModel_OneLight")
            throw new Exception("Unexpected lighting technique: " + effect.CurrentTechnique.Name);
        using var cloneBase = effect.Clone();
        if (cloneBase is not SkinnedModelBasicEffect clone)
            throw new Exception("Clone did not return SkinnedModelBasicEffect: " + cloneBase.GetType().FullName);
        if (clone.World != effect.World || clone.View != effect.View || clone.Projection != effect.Projection)
            throw new Exception("Clone lost matrix state");
        if (clone.Bones[0] != effect.Bones[0]) throw new Exception("Clone lost bone state");
        if (clone.Material.DiffuseColor != effect.Material.DiffuseColor ||
            clone.Material.SpecularPower != effect.Material.SpecularPower)
            throw new Exception("Clone lost material state");
        if (clone.CurrentTechnique.Name != effect.CurrentTechnique.Name)
            throw new Exception("Clone lost selected technique");
        Console.WriteLine("[SUCCESS] Embedded effect construction, parameters and clone checks passed");
    }
}