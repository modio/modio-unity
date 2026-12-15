using System.Collections.Generic;
using System.Linq;
using Modio.Mods.Builder;
using UnityEngine;

namespace Modio.Unity.Extensions
{
    /// <summary>
    /// Extension methods for <see cref="ModBuilder"/> that're Unity Runtime specific.
    /// </summary>
    public static class ModioUnityBuilderExtensions
    {
        public static ModBuilder SetLogo(this ModBuilder builder, Texture2D image)
        {
            byte[] imageBytes = image.ConvertToByteArray();

            return builder.SetLogo(imageBytes, ImageFormat.Png);
        }
        
        /// <summary>
        /// Set the gallery image for this mod, overwriting existing gallery images on the mod.io API to just what's
        /// uploaded.
        /// </summary>
        /// <param name="image">A <see cref="Texture2D"/> to upload.</param>
        /// <remarks>Can be used alongside <see cref="SetGallery(ModBuilder, ICollection&lt;Texture2D&gt;)"/> with images from both sources
        /// uploaded.</remarks>
        public static ModBuilder SetGallery(this ModBuilder builder, Texture2D image)
        {
            byte[] imageBytes = image.ConvertToByteArray();

            return builder.SetGallery(imageBytes, ImageFormat.Png);
        }
        
        /// <summary>
        /// Set the gallery images for this mod, overwriting existing gallery images on the mod.io API to just what's
        /// uploaded.
        /// </summary>
        /// <param name="images">A collection of <see cref="Texture2D"/>s to upload.</param>
        /// <remarks>Can be used alongside <see cref="SetGallery(ModBuilder, Texture2D)"/> with images from both sources
        /// uploaded.</remarks>
        public static ModBuilder SetGallery(this ModBuilder builder, ICollection<Texture2D> images)
        {
            byte[][] imageBytes = images.Select(texture => texture.ConvertToByteArray()).ToArray();

            return builder.SetGallery(imageBytes, ImageFormat.Png);
        }
        
        /// <summary>
        /// Upload the provided gallery images to this mod, preserving images already previously uploaded to the mod.io
        /// API.
        /// </summary>
        /// <param name="image">A <see cref="Texture2D"/> to upload.</param>
        /// <remarks>Can be used alongside <see cref="AppendGallery(ModBuilder, ICollection&lt;Texture2D&gt;)"/> with images from both sources
        /// uploaded.</remarks>
        public static ModBuilder AppendGallery(this ModBuilder builder, Texture2D image)
        {
            byte[] imageBytes = image.ConvertToByteArray();

            return builder.AppendGallery(imageBytes, ImageFormat.Png);
        }
        
        /// <summary>
        /// Upload the provided gallery images to this mod, preserving images already previously uploaded to the mod.io
        /// API.
        /// </summary>
        /// <param name="images">A collection of <see cref="Texture2D"/>s to upload.</param>
        /// <remarks>Can be used alongside <see cref="AppendGallery(ModBuilder, Texture2D)"/> with images from both sources
        /// uploaded.</remarks>
        public static ModBuilder AppendGallery(this ModBuilder builder, ICollection<Texture2D> images)
        {
            byte[][] imageBytes = images.Select(texture => texture.ConvertToByteArray()).ToArray();

            return builder.AppendGallery(imageBytes, ImageFormat.Png);
        }

        /// <summary>
        /// Unity imports textures as not readable by default. This is due to it needing to store memory when marking
        /// the texture as readable and is tedious for creators to do for every image. Having all images marked as
        /// readable is also incredibly memory intensive, so instead we handle it by creating a new texture
        /// here in code which defaults isReadable to true
        /// </summary>
        /// <remarks>Not used currently, leaving here for future reference as its useful code.</remarks>
        static byte[] ConvertToByteArray(this Texture2D texture)
        {
            // RenderTexture is used to get uncompressed data out of a compressed texture2d by going through GPU
            RenderTexture renderTex = RenderTexture.GetTemporary(
                texture.width,
                texture.height,
                0,
                RenderTextureFormat.ARGB32
            );
            
            Graphics.Blit(texture, renderTex);
            
            // If a game or env relies on an active render texture, we don't want to bork it while doing this, so we cache
            // the active render texture here just in case
            RenderTexture previousActive = RenderTexture.active;
            RenderTexture.active = renderTex;

            var image = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, texture.mipmapCount > 1f);
            
            image.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
            image.Apply();

            RenderTexture.active = previousActive;
            RenderTexture.ReleaseTemporary(renderTex);

            return image.EncodeToPNG();
        }
    }
}
