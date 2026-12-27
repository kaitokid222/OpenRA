// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using OpenRA.Primitives;

namespace OpenRA
{
	// Simulation traits also use sequence lengths, palette and projection metadata.
	// Keep the normal asset and animation loaders, without a display or native drivers.
	sealed class SimulationPlatform : IPlatform, IPlatformWindow, IGraphicsContext, IShader, IIndexBuffer, IFont
	{
		public IPlatformWindow CreateWindow(Size size, WindowMode windowMode, float scaleModifier,
			int vertexBatchSize, int indexBatchSize, int videoDisplay, GLProfile profile) => this;
		public ISoundEngine CreateSound(string device) => new SilentSound();
		public IFont CreateFont(byte[] data) => this;
		public FontGlyph CreateGlyph(char c, int size, float deviceScale) => default;

		public IGraphicsContext Context => this;
		public Size NativeWindowSize => new(640, 480);
		public Size EffectiveWindowSize => NativeWindowSize;
		public Size SurfaceSize => NativeWindowSize;
		public float NativeWindowScale => 1;
		public float EffectiveWindowScale => 1;
		public int DisplayCount => 0;
		public int CurrentDisplay => 0;
		public bool HasInputFocus => false;
		public bool IsSuspended => false;
		public WindowMode WindowMode => WindowMode.Windowed;
		public bool IsMaximized => false;
		public event Action<float, float, float, float> OnWindowScaleChanged { add { } remove { } }
		public event Action OnWindowSizeChanged { add { } remove { } }
		public void ApplyWindowSettings(GraphicSettings settings) { }
		public bool ConfigureWindowChrome(int titleHeight, int buttonsWidth) => false;
		public void MinimizeWindow() { }
		public void ToggleWindowMaximized() { }
		public void PumpInput(IInputHandler inputHandler) { }
		public string GetClipboardText() => "";
		public bool SetClipboardText(string text) => false;
		public void GrabWindowMouseFocus() { }
		public void ReleaseWindowMouseFocus() { }
		public IHardwareCursor CreateHardwareCursor(string name, Size size, byte[] data, int2 hotspot, bool pixelDouble) => null;
		public void SetHardwareCursor(IHardwareCursor cursor) { }
		public void SetWindowTitle(string title) { }
		public void SetRelativeMouseMode(bool mode) { }
		public void SetScaleModifier(float scale) { }
		public GLProfile GLProfile => GLProfile.Automatic;
		public GLProfile[] SupportedGLProfiles => [];
		public string GLVersion => "Headless";

		public bool TryOpenUrl(string url) => false;
		public IVertexBuffer<T> CreateVertexBuffer<T>(T[] data, bool dynamic = true) where T : struct => new EmptyBuffer<T>();
		public IVertexBuffer<T> CreateEmptyVertexBuffer<T>(int size) where T : struct => new EmptyBuffer<T>();
		public T[] CreateVertices<T>(int size) where T : struct => new T[size];
		public IIndexBuffer CreateIndexBuffer(uint[] indices) => this;
		public ITexture CreateTexture() => new Surface(default);
		public IFrameBuffer CreateFrameBuffer(Size size) => new Surface(size);
		public IFrameBuffer CreateFrameBuffer(Size size, Color clearColor) => new Surface(size);
		public IShader CreateShader(IShaderBindings shaderBindings) => this;
		public void EnableScissor(int x, int y, int width, int height) { }
		public void DisableScissor() { }
		public void Present() => throw new NotSupportedException("A recovery simulation cannot present frames.");
		public void DrawPrimitives(PrimitiveType pt, int firstVertex, int numVertices) { }
		public void DrawElements(int numIndices, int offset) { }
		public void Clear() { }
		public void EnableDepthBuffer() { }
		public void DisableDepthBuffer() { }
		public void ClearDepthBuffer() { }
		public void SetSilhouettePass(SilhouettePass pass, byte reference) { }
		public void SetBlendMode(BlendMode mode) { }
		public void SetVSyncEnabled(bool enabled) { }
		public void SetBool(string name, bool value) { }
		public void SetVec(string name, float x) { }
		public void SetVec(string name, float x, float y) { }
		public void SetVec(string name, float x, float y, float z) { }
		public void SetVec(string name, ReadOnlyMemory<float> vec, int length) { }
		public void SetTexture(string param, ITexture texture) { }
		public void SetMatrix(string param, float[] mtx) { }
		public void PrepareRender() { }
		public void Bind() { }
		public void Dispose() { }

		sealed class EmptyBuffer<T> : IVertexBuffer<T> where T : struct
		{
			public void Bind() { }
			public void SetData(T[] vertices, int length) { }
			public void SetData(ref T[] vertices, int length) { }
			public void SetData(T[] vertices, int offset, int start, int length) { }
			public void Dispose() { }
		}

		sealed class Surface : ITexture, IFrameBuffer
		{
			public Size Size { get; private set; }
			public Surface(Size size) { Size = size; }
			public TextureScaleFilter ScaleFilter { get; set; }
			public ITexture Texture => this;
			public void SetData(byte[] colors, int width, int height) => Size = new Size(width, height);
			public void SetFloatData(float[] data, int width, int height) => Size = new Size(width, height);
			public void SetSubData(byte[] colors, int xoffset, int yoffset, int width, int height) { }
			public void SetDataFromReadBuffer(Rectangle rect) => throw new NotSupportedException();
			public byte[] GetData() => new byte[4 * Size.Width * Size.Height];
			public void Bind() { }
			public void Unbind() { }
			public void EnableScissor(Rectangle rect) { }
			public void DisableScissor() { }
			public void Dispose() { }
		}

		sealed class SilentSound : ISoundEngine
		{
			public bool Dummy => true;
			public float Volume { get; set; }
			public SoundDevice[] AvailableDevices() => [];
			public ISoundSource AddSoundSourceFromMemory(byte[] data, int channels, int sampleBits, int sampleRate) => null;
			public ISound Play2D(ISoundSource source, bool loop, bool relative, WPos pos, float volume, bool attenuateVolume) => null;
			public ISound Play2DStream(System.IO.Stream stream, int channels, int sampleBits, int sampleRate, bool loop, bool relative, WPos pos, float volume) => null;
			public void PauseSound(ISound sound, bool paused) { }
			public void SetAllSoundsPaused(bool paused) { }
			public void SetSoundVolume(float volume, ISound music, ISound video) { }
			public void StopSound(ISound sound) { }
			public void StopAllSounds() { }
			public void SetListenerPosition(WPos position) { }
			public void SetSoundLooping(bool looping, ISound sound) { }
			public void SetSoundPosition(ISound sound, WPos position) { }
			public void Dispose() { }
		}
	}
}
