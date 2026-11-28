using ColorVision.Common.Utilities;
using log4net;
using Newtonsoft.Json;
using System.IO;

namespace ProjectKB.Auth
{
    public class KBAuthConfig
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(KBAuthConfig));
        public static KBAuthConfig Instance { get; } = new();
        private readonly KBConfigurationFile passwordFile;
        private readonly object gate = new();
        private bool permissionControlEnabled;

        /// <summary>
        /// 管理员账号
        /// </summary>
        public string AdminUserName { get; set; } = "admin";

        /// <summary>
        /// 是否启用ProjectKB权限控制；默认关闭，关闭时所有功能可用。
        /// </summary>
        public bool EnablePermissionControl
        {
            get => LoadError != null || permissionControlEnabled;
            set => permissionControlEnabled = value;
        }

        /// <summary>
        /// 管理员密码的SHA256哈希值
        /// </summary>
        public string AdminPasswordHash { get; set; } = string.Empty;

        /// <summary>
        /// 密码盐值
        /// </summary>
        public string AdminPasswordSalt { get; set; } = string.Empty;

        /// <summary>
        /// 空闲超时时间（分钟），0表示不超时
        /// </summary>
        public int IdleTimeoutMinutes { get; set; } = 30;

        /// <summary>
        /// 是否已初始化（首次使用时设置默认密码）
        /// </summary>
        public bool IsInitialized { get; set; }

        public static string PasswordFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ColorVision",
            "Config",
            "kb.auth.json");

        [JsonIgnore]
        private bool _passwordFileLoaded;
        internal string? LoadError { get; private set; }

        [JsonIgnore]
        internal const string DefaultUserName = "admin";

        [JsonIgnore]
        internal const string DefaultPassword = "admin";

        public KBAuthConfig() : this(PasswordFilePath) { }

        internal KBAuthConfig(string passwordPath) => passwordFile = new KBConfigurationFile(passwordPath);

        /// <summary>
        /// 初始化默认账号密码（仅首次）
        /// </summary>
        public void EnsureInitialized()
        {
            lock (gate)
            {
                if (_passwordFileLoaded) return;
                _passwordFileLoaded = true;

                try
                {
                    var data = passwordFile.Load<PasswordFileData>();
                    if (data == null)
                    {
                        string salt = GenerateSalt();
                        data = new PasswordFileData
                        {
                            AdminPasswordSalt = salt,
                            AdminPasswordHash = HashPassword(DefaultPassword, salt),
                            IsInitialized = true
                        };
                        passwordFile.Save(data);
                    }
                    else if (!data.IsInitialized || string.IsNullOrWhiteSpace(data.AdminPasswordHash) || string.IsNullOrWhiteSpace(data.AdminPasswordSalt))
                    {
                        throw new InvalidDataException("权限配置缺少已初始化的凭据。");
                    }

                    Apply(data);
                }
                catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
                {
                    LoadError = DisplayText.Get("键盘权限配置不可用，已锁定管理员功能。请恢复配置后重启软件。");
                    IsInitialized = false;
                    AdminPasswordHash = string.Empty;
                    AdminPasswordSalt = string.Empty;
                    log.Error($"{LoadError} kb.auth.json ({ex.GetType().Name})");
                }
            }
        }

        /// <summary>
        /// 验证账号密码是否正确
        /// </summary>
        public bool VerifyCredentials(string userName, string password)
        {
            if (!string.Equals(userName?.Trim(), AdminUserName, StringComparison.OrdinalIgnoreCase))
                return false;

            return VerifyPassword(password);
        }

        /// <summary>
        /// 验证密码是否正确
        /// </summary>
        public bool VerifyPassword(string password)
        {
            if (LoadError != null || string.IsNullOrEmpty(AdminPasswordHash) || string.IsNullOrEmpty(AdminPasswordSalt))
                return false;

            string hashed = HashPassword(password, AdminPasswordSalt);
            return string.Equals(hashed, AdminPasswordHash, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 设置新密码
        /// </summary>
        public void SetPassword(string newPassword)
        {
            AdminPasswordSalt = GenerateSalt();
            AdminPasswordHash = HashPassword(newPassword, AdminPasswordSalt);
        }

        /// <summary>
        /// 修改密码（验证旧密码后设置新密码）
        /// </summary>
        public bool ChangePassword(string oldPassword, string newPassword)
        {
            lock (gate)
            {
                if (!VerifyPassword(oldPassword)) return false;
                string salt = GenerateSalt();
                return TrySave(data => data with { AdminPasswordSalt = salt, AdminPasswordHash = HashPassword(newPassword, salt) });
            }
        }

        internal bool TrySetPermissionControl(bool value) => TrySave(data => data with { EnablePermissionControl = value });
        internal bool TrySetIdleTimeout(int minutes) => TrySave(data => data with { IdleTimeoutMinutes = minutes });

        private bool TrySave(Func<PasswordFileData, PasswordFileData> update)
        {
            lock (gate)
            {
                EnsureInitialized();
                if (LoadError != null) return false;

                var data = update(new PasswordFileData
                {
                    AdminUserName = AdminUserName,
                    EnablePermissionControl = EnablePermissionControl,
                    AdminPasswordHash = AdminPasswordHash,
                    AdminPasswordSalt = AdminPasswordSalt,
                    IdleTimeoutMinutes = IdleTimeoutMinutes,
                    IsInitialized = IsInitialized
                });
                try
                {
                    passwordFile.Save(data);
                    Apply(data);
                    return true;
                }
                catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
                {
                    log.Error($"保存键盘权限配置 kb.auth.json 失败。 ({ex.GetType().Name})");
                    return false;
                }
            }
        }

        private void Apply(PasswordFileData data)
        {
            AdminUserName = string.IsNullOrWhiteSpace(data.AdminUserName) ? DefaultUserName : data.AdminUserName;
            EnablePermissionControl = data.EnablePermissionControl;
            AdminPasswordHash = data.AdminPasswordHash ?? string.Empty;
            AdminPasswordSalt = data.AdminPasswordSalt ?? string.Empty;
            IdleTimeoutMinutes = data.IdleTimeoutMinutes;
            IsInitialized = data.IsInitialized;
        }

        private sealed record PasswordFileData
        {
            public string AdminUserName { get; init; } = DefaultUserName;
            [JsonProperty(Required = Required.Always)]
            public bool EnablePermissionControl { get; init; }
            [JsonProperty(Required = Required.Always)]
            public string AdminPasswordHash { get; init; } = string.Empty;
            [JsonProperty(Required = Required.Always)]
            public string AdminPasswordSalt { get; init; } = string.Empty;
            public int IdleTimeoutMinutes { get; init; } = 30;
            [JsonProperty(Required = Required.Always)]
            public bool IsInitialized { get; init; }
        }

        private static string GenerateSalt()
        {
            byte[] saltBytes = new byte[16];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(saltBytes);
            }
            return Convert.ToBase64String(saltBytes);
        }

        private static string HashPassword(string password, string salt)
        {
            return Cryptography.GetSha256Hash(password + salt);
        }
    }
}
