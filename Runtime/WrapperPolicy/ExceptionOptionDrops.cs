using System.Collections.Generic;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// Keys of <c>Bugsee.LogException(exception, options)</c> that the native iOS SDK no longer has an equivalent for
    /// (7.0.0-beta7 removed them, and 7.0.0 does not restore them with BugseeExceptionLoggingOptions). The wrapper says so once instead of dropping them silently.
    /// 7.2.0 reads <c>videoIncluded</c> (<c>ReportOptions.VideoIncluded</c>), which the wrapper passes; <c>includeVideo</c> is an
    /// older name that it does not read.
    /// </summary>
    public static class ExceptionOptionDrops
    {
        static readonly string[] Keys = { "labels", "includeVideo", "mergingRules" };

        /// <summary>The dropped keys present in <paramref name="options"/>, in a fixed order.</summary>
        public static List<string> PresentIn(IDictionary<string, object> options)
        {
            var found = new List<string>();
            if (options == null) return found;
            foreach (var key in Keys)
            {
                if (options.ContainsKey(key)) found.Add(key);
            }

            return found;
        }

        public static string Message(IList<string> keys) =>
            "LogException option(s) " + string.Join(", ", keys) +
            " are ignored by this iOS SDK: a logged exception takes no labels and has no merging rules. To leave the video out, " +
            "set ReportOptions.VideoIncluded (\"videoIncluded\") to false.";
    }
}
