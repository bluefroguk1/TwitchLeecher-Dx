using System;
using System.IO;

namespace TwitchLeecher.Shared.IO
{
    public static class FileSystem
    {
        #region Properties

        public static string InvalidFilenameChars
        {
            get
            {
                return new string(Path.GetInvalidFileNameChars()).Replace(".", "");
            }
        }

        #endregion Properties
        
        #region Methods

        public static void CleanDirectory(string directory)
        {
            DirectoryInfo dirInfo = new DirectoryInfo(directory);

            if (dirInfo.Exists)
            {
                foreach (FileInfo file in dirInfo.GetFiles())
                {
                    DeleteFile(file.FullName);
                }

                foreach (DirectoryInfo dir in dirInfo.GetDirectories())
                {
                    DeleteDirectory(dir.FullName);
                }
            }
        }

        public static void CopyFile(string sourceFile, string targetDir, string newFileName = null)
        {
            CreateDirectory(targetDir);

            FileInfo fileInfo = new FileInfo(sourceFile);

            string targetFile = Path.Combine(targetDir, newFileName ?? fileInfo.Name);

            ResetFileAttributes(targetFile);

            File.Copy(fileInfo.FullName, targetFile, true);
        }

        public static void CreateDirectory(string directory)
        {
            DirectoryInfo dirInfo = new DirectoryInfo(directory);

            if (!dirInfo.Exists)
            {
                dirInfo.Create();
            }
        }

        /// <summary>Writes a temp file, then moves it into place, so a crash or power cut never leaves half a file.</summary>
        /// <param name="ownerOnly">Linux and macOS: only this user may read the file (Windows ignores it).</param>
        public static void WriteFile(string file, Action<Stream> write, bool ownerOnly = false)
        {
            string tempFile = file + ".tmp";
            // a leftover temp file would keep its old permissions
            DeleteFile(tempFile);

            FileStreamOptions options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };

            if (ownerOnly && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (FileStream stream = new FileStream(tempFile, options))
            {
                write(stream);
                stream.Flush(true);
            }

            File.Move(tempFile, file, true);
        }

        public static void DeleteDirectory(string directory)
        {
            DirectoryInfo dirInfo = new DirectoryInfo(directory);

            if (dirInfo.Exists)
            {
                CleanDirectory(directory);
                dirInfo.Delete(true);
            }
        }

        public static void DeleteFile(string file)
        {
            FileInfo fileInfo = new FileInfo(file);

            if (fileInfo.Exists)
            {
                ResetFileAttributes(fileInfo.FullName);
                fileInfo.Delete();
            }
        }

        public static void ResetFileAttributes(string file)
        {
            if (File.Exists(file))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }

        public static bool FilenameContainsInvalidChars(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename))
            {
                return false;
            }

            foreach (char c in InvalidFilenameChars)
            {
                if (filename.Contains(c))
                {
                    return true;
                }
            }

            return false;
        }

        #endregion Methods
    }
}