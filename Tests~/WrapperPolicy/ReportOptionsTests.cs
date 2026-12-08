using System.IO;
using Bugsee.Contracts.Options;
using Bugsee.WrapperPolicy;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    public class ReportOptionsTests
    {
        // The native keys: com.bugsee.library.contracts.options.ReportOptions in the bugsee-android 7.7.0 AAR (javap -constants:
        // Domain "domain", SkipFrames "skipFrames", VideoIncluded "videoIncluded") and the iOS 7.2.0 header (BugseeReportOptionDomain
        // "domain", BugseeReportOptionSkipFrames "skipFrames", BugseeReportOptionVideoIncluded "videoIncluded"). Neither is in a
        // vendored manifest, so this is the recorded evidence: re-check it on a bump.
        [Test]
        public void Keys_are_the_native_report_option_keys()
        {
            Assert.That(ReportOptions.VideoIncluded, Is.EqualTo("videoIncluded"));
            Assert.That(ReportOptions.SkipFrames, Is.EqualTo("skipFrames"));
        }

        [Test]
        public void The_android_api_snapshot_has_the_report_options_and_the_upload_overload()
        {
            var dir = TestContext.CurrentContext.TestDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "package.json"))) dir = Path.GetDirectoryName(dir);
            var snapshots = Directory.GetFiles(Path.Combine(dir ?? "", "Tests~", "WrapperPolicy", "Fixtures", "android-sdk-api"), "*.txt");
            Assert.That(snapshots, Has.Length.EqualTo(1), "one pinned Android API snapshot");
            var api = File.ReadAllText(snapshots[0]);
            Assert.That(api, Does.Contain("public interface com.bugsee.library.contracts.options.ReportOptions {"));
            Assert.That(api, Does.Contain("  public static final java.lang.String VideoIncluded;"));
            Assert.That(api, Does.Contain("public static void upload(java.lang.String, java.lang.String, com.bugsee.library.contracts.options.IssueSeverity, java.util.List<java.lang.String>, java.util.Map<java.lang.String, java.lang.Object>);"));
            Assert.That(api, Does.Contain("public default void setVideoIncluded(boolean);"));
        }

        [Test]
        public void The_ios_dropped_option_warning_points_to_video_included()
        {
            Assert.That(ExceptionOptionDrops.Message(new[] { "includeVideo" }), Does.Contain("ReportOptions.VideoIncluded"));
        }
    }
}
