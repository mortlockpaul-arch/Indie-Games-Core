using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using XNAnimation.Effects;

// Minimal two-bone GPU skinning diagnostic. Keys 0/1/4 switch lighting, Esc exits.
internal sealed class XNAnimationRenderTest : IDisposable
{
    readonly GraphicsDevice device;
    readonly SkinnedModelBasicEffect effect;
    readonly VertexBuffer vertices;
    readonly IndexBuffer indices;
    readonly Matrix[] bones = new Matrix[SkinnedModelBasicEffect.MaxSupportedBones];
    float time;
    int lightCount = 1;
    KeyboardState previous;

    // Explicit declaration is important: XNAnimation's shader consumes blend indices/weights.
    struct SkinVertex : IVertexType
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 TexCoord;
        public Vector4 Weights;
        public Byte4 Indices;
        public static readonly VertexDeclaration Declaration = new VertexDeclaration(
            new VertexElement(0, VertexElementFormat.Vector3, VertexElementUsage.Position, 0),
            new VertexElement(12, VertexElementFormat.Vector3, VertexElementUsage.Normal, 0),
            new VertexElement(24, VertexElementFormat.Vector2, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(32, VertexElementFormat.Vector4, VertexElementUsage.BlendWeight, 0),
            new VertexElement(48, VertexElementFormat.Byte4, VertexElementUsage.BlendIndices, 0)
        );
        VertexDeclaration IVertexType.VertexDeclaration => Declaration;
        public SkinVertex(Vector3 pos, int bone)
        {
            Position = pos;
            Normal = Vector3.Backward;
            TexCoord = new Vector2((pos.X + 1f) * .5f, (pos.Y + 1f) * .5f);
            Weights = new Vector4(1, 0, 0, 0);
            Indices = new Byte4(new Vector4(bone, 0, 0, 0));
        }
    }
    public XNAnimationRenderTest(GraphicsDevice graphics)
    {
        device = graphics;
        effect = new SkinnedModelBasicEffect(device);
        for (int i = 0; i < bones.Length; i++) bones[i] = Matrix.Identity;
        var verts = new[] {
            new SkinVertex(new Vector3(-1,-.5f,0),0),
            new SkinVertex(new Vector3( 0,-.5f,0),0),
            new SkinVertex(new Vector3( 0, .5f,0),0),
            new SkinVertex(new Vector3(-1, .5f,0),0),
            new SkinVertex(new Vector3( 0,-.5f,0),1),
            new SkinVertex(new Vector3( 1,-.5f,0),1),
            new SkinVertex(new Vector3( 1, .5f,0),1),
            new SkinVertex(new Vector3( 0, .5f,0),1)
        };
        ushort[] tris = {0,1,2, 0,2,3, 4,5,6, 4,6,7};
        vertices = new VertexBuffer(device, SkinVertex.Declaration, verts.Length, BufferUsage.WriteOnly);
        vertices.SetData(verts);
        indices = new IndexBuffer(device, IndexElementSize.SixteenBits, tris.Length, BufferUsage.WriteOnly);
        indices.SetData(tris);
        effect.View = Matrix.CreateLookAt(new Vector3(0,0,5), Vector3.Zero, Vector3.Up);
        effect.Projection = Matrix.CreatePerspectiveFieldOfView(MathHelper.PiOver4, device.Viewport.AspectRatio, .1f, 100f);
        effect.Material.DiffuseColor = new Vector3(.95f,.75f,.35f);
        effect.Material.SpecularPower = 16f;
        effect.AmbientLightColor = new Vector3(.35f,.35f,.35f);
        effect.PointLights[0].Position = new Vector3(0,2,4);
        effect.PointLights[0].Color = Vector3.One;
        Console.WriteLine("[RENDER] Two-bone mesh initialized. Press 0, 1, 4 to change lighting; Esc to exit.");
    }
    public void Update(float seconds)
    {
        time = seconds;
        var keys = Keyboard.GetState();
        if (keys.IsKeyDown(Keys.D0) && !previous.IsKeyDown(Keys.D0)) lightCount = 0;
        if (keys.IsKeyDown(Keys.D1) && !previous.IsKeyDown(Keys.D1)) lightCount = 1;
        if (keys.IsKeyDown(Keys.D4) && !previous.IsKeyDown(Keys.D4)) lightCount = 4;
        previous = keys;
        bones[0] = Matrix.Identity;
        bones[1] = Matrix.CreateTranslation(-.5f,0,0) *
                   Matrix.CreateRotationZ((float)Math.Sin(time * 1.8f) * .45f) *
                   Matrix.CreateTranslation(.5f,0,0);
    }
    public void Draw()
    {
        device.RasterizerState = RasterizerState.CullNone;
        device.DepthStencilState = DepthStencilState.Default;
        device.BlendState = BlendState.Opaque;
        effect.World = Matrix.Identity;
        effect.Bones = bones;
        effect.LightEnabled = lightCount != 0;
        effect.EnabledLights = lightCount switch {
            0 => EnabledLights.One,
            1 => EnabledLights.One,
            _ => EnabledLights.Four
        };
        device.SetVertexBuffer(vertices);
        device.Indices = indices;
        foreach (EffectPass pass in effect.CurrentTechnique.Passes)
        {
            pass.Apply();
            device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, 8, 0, 4);
        }
    }
    public void Dispose() { vertices.Dispose(); indices.Dispose(); effect.Dispose(); }
}
