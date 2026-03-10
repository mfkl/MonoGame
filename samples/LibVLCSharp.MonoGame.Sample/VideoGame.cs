using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using LibVLCSharp;
using LibVLCSharp.MonoGame;

namespace LibVLCSharp.MonoGame.Sample
{
    public class VideoGame : Game
    {
        private GraphicsDeviceManager _graphics;
        private SpriteBatch _spriteBatch;
        private VideoSurface _videoSurface;
        private Texture2D _videoTexture;
        private LibVLC _libVLC;
        private int _frameCount;

        public VideoGame()
        {
            _graphics = new GraphicsDeviceManager(this);
            _graphics.PreferredBackBufferWidth = 1280;
            _graphics.PreferredBackBufferHeight = 720;
        }

        protected override void LoadContent()
        {
            _spriteBatch = new SpriteBatch(GraphicsDevice);
            _libVLC = new LibVLC(enableDebugLogs: true);
            _videoSurface = new VideoSurface(GraphicsDevice);

            var media = new Media(new Uri(
                "http://commondatastorage.googleapis.com/gtv-videos-bucket/sample/BigBuckBunny.mp4"));
            _videoSurface.Play(_libVLC, media);
        }

        protected override void Draw(GameTime gameTime)
        {
            GraphicsDevice.Clear(Color.CornflowerBlue);

            _videoTexture ??= _videoSurface.GetTexture(GraphicsDevice);
            if (_videoTexture != null && _videoSurface.UpdateTexture(_videoTexture))
            {
                _frameCount++;
                Console.WriteLine($"[VideoGame] Frame {_frameCount} updated ({_videoTexture.Width}x{_videoTexture.Height})");
            }

            if (_videoTexture != null)
            {
                _spriteBatch.Begin();
                _spriteBatch.Draw(_videoTexture, GraphicsDevice.Viewport.Bounds, Color.White);
                _spriteBatch.End();
            }

            base.Draw(gameTime);
        }

        protected override void UnloadContent()
        {
            _videoSurface?.Dispose();
            _libVLC?.Dispose();
        }
    }
}
