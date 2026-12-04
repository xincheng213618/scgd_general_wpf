using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ThreeAxisControl
{
    internal sealed class LocalOperatorAccount
    {
        private const byte FormatVersion = 1;
        private const int SaltSize = 16;
        private const int HashSize = 32;
        private const int Iterations = 600000;
        private const int HeaderSize = 1 + SaltSize + HashSize;
        private const int MaxUserNameLength = 64;
        private const int MaxUserNameBytes = MaxUserNameLength * 3;
        private static readonly Encoding AccountEncoding = new UTF8Encoding(false, true);
        private readonly string path;

        public LocalOperatorAccount(string directory)
        {
            path = Path.Combine(directory, "operator.dat");
        }

        public bool SetupRequired()
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                    throw InvalidAccount();
                return false;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
        }

        public void Create(string userName, string password)
        {
            userName = ValidateUserName(userName);
            ValidatePassword(password);
            using (AcquireWriteLock())
            {
                if (!SetupRequired())
                    throw new IOException("本机操作员账号已创建，请重新打开登录窗口。");

                var record = new AccountRecord { UserName = userName };
                SetPassword(record, password);
                WriteAccount(record, replace: false);
            }
        }

        public string GetUserName() => ReadAccount().UserName;

        public bool Verify(string userName, string password)
        {
            userName = userName?.Trim();
            if (!IsValidUserName(userName) || !CanVerifyPassword(password))
                return false;

            var record = ReadAccount();
            return MatchesPassword(record, password)
                && string.Equals(userName, record.UserName, StringComparison.OrdinalIgnoreCase);
        }

        public bool Update(string newUserName, string currentPassword, string newPassword)
        {
            newUserName = ValidateUserName(newUserName);
            if (!string.IsNullOrEmpty(newPassword))
                ValidatePassword(newPassword);

            using (AcquireWriteLock())
            {
                var record = ReadAccount();
                if (!MatchesPassword(record, currentPassword))
                    return false;

                record.UserName = newUserName;
                if (!string.IsNullOrEmpty(newPassword))
                    SetPassword(record, newPassword);
                WriteAccount(record, replace: true);
                return true;
            }
        }

        private FileStream AcquireWriteLock()
        {
            string directory = Path.GetDirectoryName(path);
            Directory.CreateDirectory(directory);
            try
            {
                return new FileStream(Path.Combine(directory, "operator.lock"), FileMode.OpenOrCreate,
                    FileAccess.Write, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32)
            {
                throw new IOException("另一个窗口正在修改本机操作员账号，请稍后重试。", ex);
            }
        }

        private AccountRecord ReadAccount()
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new BinaryReader(stream, AccountEncoding))
            {
                long length = stream.Length;
                if (length <= HeaderSize || length > HeaderSize + MaxUserNameBytes || reader.ReadByte() != FormatVersion)
                    throw InvalidAccount();

                var record = new AccountRecord
                {
                    PasswordSalt = ReadBytes(reader, SaltSize),
                    PasswordHash = ReadBytes(reader, HashSize)
                };

                try
                {
                    record.UserName = AccountEncoding.GetString(ReadBytes(reader, (int)length - HeaderSize));
                }
                catch (DecoderFallbackException ex)
                {
                    throw new InvalidDataException("操作员账号文件无效。", ex);
                }

                if (!IsValidUserName(record.UserName))
                    throw InvalidAccount();

                return record;
            }
        }

        private void WriteAccount(AccountRecord record, bool replace)
        {
            string temporaryPath = Path.Combine(Path.GetDirectoryName(path), $"operator-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream, AccountEncoding))
                {
                    writer.Write(FormatVersion);
                    writer.Write(record.PasswordSalt);
                    writer.Write(record.PasswordHash);
                    writer.Write(AccountEncoding.GetBytes(record.UserName));
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                if (replace)
                    File.Replace(temporaryPath, path, null);
                else
                    File.Move(temporaryPath, path);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private static byte[] ReadBytes(BinaryReader reader, int count)
        {
            byte[] data = reader.ReadBytes(count);
            if (data.Length != count)
                throw InvalidAccount();
            return data;
        }

        private static InvalidDataException InvalidAccount() => new InvalidDataException("操作员账号文件无效。");

        private static string ValidateUserName(string userName)
        {
            userName = userName?.Trim();
            if (!IsValidUserName(userName))
                throw new ArgumentException("请输入 1 至 64 个字符的用户名，且不能包含控制字符。");

            try
            {
                AccountEncoding.GetByteCount(userName);
            }
            catch (EncoderFallbackException ex)
            {
                throw new ArgumentException("用户名包含无效字符。", ex);
            }

            return userName;
        }

        private static bool IsValidUserName(string userName) => !string.IsNullOrWhiteSpace(userName)
            && userName.Length <= MaxUserNameLength && !userName.Any(char.IsControl);

        private static void ValidatePassword(string password)
        {
            if (!CanVerifyPassword(password) || password.Length < 12 || string.IsNullOrWhiteSpace(password))
                throw new ArgumentException("请输入 12 至 256 个字符的密码，且不能全为空白。");
        }

        private static bool CanVerifyPassword(string password) => !string.IsNullOrEmpty(password) && password.Length <= 256;

        private static bool MatchesPassword(AccountRecord record, string password)
        {
            if (!CanVerifyPassword(password))
                return false;

            byte[] candidateHash = DerivePasswordHash(password, record.PasswordSalt);
            try
            {
                return HashesMatch(record.PasswordHash, candidateHash);
            }
            finally
            {
                Array.Clear(candidateHash, 0, candidateHash.Length);
            }
        }

        private static void SetPassword(AccountRecord record, string password)
        {
            record.PasswordSalt = RandomBytes(SaltSize);
            record.PasswordHash = DerivePasswordHash(password, record.PasswordSalt);
        }

        private static byte[] DerivePasswordHash(string password, byte[] salt)
        {
            using (var derivation = new Rfc2898DeriveBytes(password, salt, Iterations, HashAlgorithmName.SHA256))
                return derivation.GetBytes(HashSize);
        }

        private static bool HashesMatch(byte[] expectedHash, byte[] candidateHash)
        {
            int difference = 0;
            for (int index = 0; index < HashSize; index++)
                difference |= expectedHash[index] ^ candidateHash[index];
            return difference == 0;
        }

        private static byte[] RandomBytes(int length)
        {
            var bytes = new byte[length];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);
            return bytes;
        }

        private sealed class AccountRecord
        {
            public string UserName;
            public byte[] PasswordSalt;
            public byte[] PasswordHash;
        }
    }
}
