using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;

namespace TrayChat
{
    public class ChatMessage
    {
        public long Id; // Unix time in milliseconds, bumped when needed so it always increases
        public bool FromPhone;
        public string Text = "";
        public string Photo = ""; // file name in the photos folder, empty for a text message
        public int Width, Height; // of the thumbnail
    }

    // The last 50 messages, kept on disk. A photo is deleted together with its message.
    public class Store
    {
        public const int Keep = 50;
        const int MaxText = 20000, ThumbnailSide = 480;

        // Indexed by the EXIF orientation that phone cameras write instead of turning the pixels.
        static readonly RotateFlipType[] Turns =
        {
            RotateFlipType.RotateNoneFlipNone, RotateFlipType.RotateNoneFlipNone, RotateFlipType.RotateNoneFlipX,
            RotateFlipType.Rotate180FlipNone, RotateFlipType.Rotate180FlipX, RotateFlipType.Rotate90FlipX,
            RotateFlipType.Rotate90FlipNone, RotateFlipType.Rotate270FlipX, RotateFlipType.Rotate270FlipNone
        };

        readonly object adding = new object();
        readonly string chatFile, photos;
        volatile ChatMessage[] messages = new ChatMessage[0]; // replaced, never changed, so reading needs no lock

        public event Action<ChatMessage> Added = delegate { };

        public Store(string folder)
        {
            chatFile = Path.Combine(folder, "chat.dat");
            photos = Path.Combine(folder, "photos");
            if (File.Exists(chatFile))
            {
                byte[] data = File.ReadAllBytes(chatFile);
                try { messages = Read(data); }
                catch (Exception)
                {
                    // Damaged file: set the whole folder aside instead of losing it.
                    Directory.Move(folder, folder + "-damaged-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                }
            }
            Directory.CreateDirectory(photos);
            var used = new HashSet<string>(messages.SelectMany(m => new[] { PhotoPath(m), ThumbnailPath(m) }));
            foreach (string file in Directory.GetFiles(photos)) if (!used.Contains(file)) Delete(file);
        }

        public string PhotoPath(ChatMessage m) { return Path.Combine(photos, m.Photo); }

        public string ThumbnailPath(ChatMessage m) { return PhotoPath(m) + ".thumb"; }

        public ChatMessage[] After(long id) { return messages.Where(m => m.Id > id).ToArray(); }

        public void AddText(bool fromPhone, string text)
        {
            if (text.Trim() == "") return;
            if (text.Length > MaxText) throw new ArgumentException("That message is too long. The limit is 20,000 characters.");
            Add(new ChatMessage { FromPhone = fromPhone, Text = text.Replace("\r\n", "\n") });
        }

        public void AddPhoto(bool fromPhone, string file)
        {
            string extension;
            using (Bitmap thumbnail = Thumbnail(file, out extension))
            {
                var m = new ChatMessage
                {
                    FromPhone = fromPhone,
                    Photo = Guid.NewGuid().ToString("N") + extension,
                    Width = thumbnail.Width,
                    Height = thumbnail.Height
                };
                try
                {
                    File.Copy(file, PhotoPath(m));
                    File.SetAttributes(PhotoPath(m), FileAttributes.Normal); // a read-only copy could never be deleted
                    thumbnail.Save(ThumbnailPath(m), ImageFormat.Jpeg);
                    Add(m);
                }
                catch (Exception)
                {
                    DeletePhoto(m);
                    throw;
                }
            }
        }

        void Add(ChatMessage m)
        {
            lock (adding)
            {
                long last = messages.Length == 0 ? 0 : messages[messages.Length - 1].Id;
                m.Id = Math.Max(last + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                ChatMessage[] all = messages.Concat(new[] { m }).ToArray();
                ChatMessage[] kept = all.Skip(all.Length - Keep).ToArray();
                Save(kept); // throws before anything changes, so a full disk loses nothing
                messages = kept;
                foreach (ChatMessage old in all.Take(all.Length - Keep)) DeletePhoto(old);
                Added(m);
            }
        }

        void Save(ChatMessage[] list)
        {
            string next = chatFile + ".new";
            using (var file = File.Create(next))
            using (var writer = new BinaryWriter(file, Encoding.UTF8))
            {
                writer.Write(list.Length);
                foreach (ChatMessage m in list)
                {
                    writer.Write(m.Id);
                    writer.Write(m.FromPhone);
                    writer.Write(m.Text);
                    writer.Write(m.Photo);
                    writer.Write(m.Width);
                    writer.Write(m.Height);
                }
                writer.Flush();
                file.Flush(true); // on disk before the old file goes, in case of a power cut
            }
            if (File.Exists(chatFile)) File.Replace(next, chatFile, null);
            else File.Move(next, chatFile);
        }

        static ChatMessage[] Read(byte[] data)
        {
            using (var reader = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
            {
                var list = new List<ChatMessage>();
                for (int left = reader.ReadInt32(); left > 0; left--)
                    list.Add(new ChatMessage
                    {
                        Id = reader.ReadInt64(),
                        FromPhone = reader.ReadBoolean(),
                        Text = reader.ReadString(),
                        Photo = reader.ReadString(),
                        Width = reader.ReadInt32(),
                        Height = reader.ReadInt32()
                    });
                return list.ToArray();
            }
        }

        // Also decides the file extension, from the content. A name sent by the phone is never trusted,
        // because clicking a photo on the PC opens the file.
        static Bitmap Thumbnail(string file, out string extension)
        {
            try
            {
                using (var stream = File.OpenRead(file))
                using (var image = Image.FromStream(stream, false, false))
                {
                    if (image.RawFormat.Equals(ImageFormat.Jpeg)) extension = ".jpg";
                    else if (image.RawFormat.Equals(ImageFormat.Png)) extension = ".png";
                    else if (image.RawFormat.Equals(ImageFormat.Gif)) extension = ".gif";
                    else if (image.RawFormat.Equals(ImageFormat.Bmp)) extension = ".bmp";
                    else throw new InvalidDataException();

                    double scale = Math.Min(1, (double)ThumbnailSide / Math.Max(image.Width, image.Height));
                    var small = new Bitmap(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
                    using (var g = Graphics.FromImage(small))
                    {
                        g.Clear(Color.White);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(image, 0, 0, small.Width, small.Height);
                    }
                    const int Orientation = 0x112;
                    if (image.PropertyIdList.Contains(Orientation))
                    {
                        int turn = image.GetPropertyItem(Orientation).Value[0];
                        if (turn < Turns.Length) small.RotateFlip(Turns[turn]);
                    }
                    return small;
                }
            }
            catch (Exception e)
            {
                if (e is FileNotFoundException || e is UnauthorizedAccessException) throw;
                throw new InvalidDataException("That isn't a picture this app can read. JPG, PNG, GIF and BMP work.");
            }
        }

        void DeletePhoto(ChatMessage m)
        {
            if (m.Photo == "") return;
            Delete(PhotoPath(m));
            Delete(ThumbnailPath(m));
        }

        static void Delete(string file)
        {
            try { File.Delete(file); }
            catch (IOException) { } // open somewhere; the next start removes it
            catch (UnauthorizedAccessException) { }
        }
    }
}
