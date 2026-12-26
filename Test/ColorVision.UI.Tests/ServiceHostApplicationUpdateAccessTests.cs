using ColorVisionServiceHost;
using System.IO;
using System.Security.Principal;

namespace ColorVision.UI.Tests
{
    public sealed class ServiceHostApplicationUpdateAccessTests
    {
        [Fact]
        public void UpdateAccessIsRestrictedToCallingColorVisionDirectoryAndUser()
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionServiceHostTest-").FullName;
            string processPath = Path.Combine(tempDirectory, "ColorVision.exe");
            File.WriteAllBytes(processPath, []);

            try
            {
                string userSid = WindowsIdentity.GetCurrent().User!.Value;
                string[] arguments = ServiceHostCommandHandler.BuildApplicationUpdateAccessArguments(new ServiceHostRequestContext
                {
                    ProcessPath = processPath,
                    UserSid = userSid,
                });

                Assert.Equal(Path.GetFullPath(tempDirectory), arguments[0]);
                Assert.Equal("/grant:r", arguments[1]);
                Assert.Equal($"*{userSid}:(OI)(CI)M", arguments[2]);
                Assert.Equal(new[] { "/T", "/C", "/Q" }, arguments[3..]);
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }
    }
}
