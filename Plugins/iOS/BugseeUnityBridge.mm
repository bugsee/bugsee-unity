#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <objc/message.h>
#import <objc/runtime.h>
#include <TargetConditionals.h>
#include <stdlib.h>
#include <string.h>

#if __has_include(<Bugsee/Bugsee.h>)
#import <Bugsee/Bugsee.h>
#import <Bugsee/BugseeSPI.h>
#define BUGSEE_IOS_SDK 1
#elif __has_include("Bugsee/Bugsee.h")
#import "Bugsee/Bugsee.h"
#import "Bugsee/BugseeSPI.h"
#define BUGSEE_IOS_SDK 1
#else
#define BUGSEE_IOS_SDK 0
#endif

#if BUGSEE_IOS_SDK

static id BugseeDeserializeJson(const char *string)
{
    if (!string) {
        return nil;
    }
    NSError *err = nil;
    // Bytes that are not valid UTF-8 make stringWithUTF8String: return nil, and nil data raises in the JSON parser.
    NSString *text = [NSString stringWithUTF8String:string];
    if (!text) {
        return nil;
    }
    NSData *jsonData = [text dataUsingEncoding:NSUTF8StringEncoding];
    id obj = [NSJSONSerialization JSONObjectWithData:jsonData
                                             options:NSJSONReadingAllowFragments
                                               error:&err];
    return err ? nil : obj;
}

static NSString *BugseeNSString(const char *c)
{
    return c ? [NSString stringWithUTF8String:c] : nil;
}

static void BugseeRunOnMain(dispatch_block_t block)
{
    if ([NSThread isMainThread]) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
}

typedef void (*BugseeManagedReportCreateCallback)(int succeeded, uint64_t uploadToken);

// Written on the Unity thread, read on the SDK's completion queue: guard with one lock.
static NSObject *gManagedReportUploadLock = [NSObject new];
static uint64_t gManagedReportUploadFence;

static BOOL BugseeManagedReportUploadStillActive(uint64_t uploadId, uint64_t uploadFence)
{
    @synchronized (gManagedReportUploadLock) {
        return uploadId != 0 && uploadFence == gManagedReportUploadFence;
    }
}

static void BugseeBridgeSetAttachmentMimeTypeIfNeeded(id attachment, NSString *mimeType)
{
    if (!attachment || mimeType.length == 0) {
        return;
    }
    if ([attachment conformsToProtocol:@protocol(BGSAttachmentContract)]) {
        ((id<BGSAttachmentContract>)attachment).mimeType = mimeType;
        return;
    }
    if ([attachment respondsToSelector:@selector(setMimeType:)]) {
        [attachment performSelector:@selector(setMimeType:) withObject:mimeType];
    }
}

static void BugseeBridgeApplyExtendedReportDict(BugseeExtendedReport *report, NSDictionary *d)
{
    if (![d isKindOfClass:[NSDictionary class]] || !report) {
        return;
    }

    id summary = d[@"summary"];
    if ([summary isKindOfClass:[NSString class]]) {
        [report setSummary:summary];
    }
    id desc = d[@"description"];
    if ([desc isKindOfClass:[NSString class]]) {
        [report setDescription:desc];
    }
    id sev = d[@"severity"];
    if ([sev respondsToSelector:@selector(integerValue)]) {
        NSInteger sevVal = [sev integerValue];
        if (sevVal != 0) {
            [report setSeverity:(BugseeSeverityLevel)sevVal];
        }
    }
    // BugseeExtendedReport.videoIncluded (iOS SDK 7.2.0), read at upload. Sent only when set from C#; a JSON boolean only.
    id video = d[@"videoIncluded"];
    if ([video isKindOfClass:[NSNumber class]] && CFGetTypeID((__bridge CFTypeRef)video) == CFBooleanGetTypeID()) {
        report.videoIncluded = [video boolValue];
    }

    id labels = d[@"labels"];
    if ([labels isKindOfClass:[NSArray class]]) {
        NSMutableArray<NSString *> *clean = [NSMutableArray array];
        for (id label in (NSArray *)labels) {
            if ([label isKindOfClass:[NSString class]]) {
                [clean addObject:label];
            }
        }
        report.labels = clean;
    }

    id removals = d[@"attributeRemovals"];
    if ([removals isKindOfClass:[NSArray class]]) {
        for (id name in (NSArray *)removals) {
            if ([name isKindOfClass:[NSString class]]) {
                [report clearAttribute:(NSString *)name];
            }
        }
    }

    id replaceAll = d[@"attributesReplaceAll"];
    BOOL shouldReplaceAll = [replaceAll respondsToSelector:@selector(boolValue)] && [replaceAll boolValue];

    id attrs = d[@"attributes"];
    if ([attrs isKindOfClass:[NSDictionary class]]) {
        if (shouldReplaceAll) {
            [report clearAllAttributes];
        }
        [(NSDictionary *)attrs enumerateKeysAndObjectsUsingBlock:^(id key, id obj, BOOL *stop) {
            if ([key isKindOfClass:[NSString class]]) {
                [report setAttribute:(NSString *)key withValue:obj];
            }
        }];
    } else if (shouldReplaceAll) {
        [report clearAllAttributes];
    }

    id attachments = d[@"attachments"];
    if ([attachments isKindOfClass:[NSArray class]]) {
        [report clearAllAttachments];
        for (id item in (NSArray *)attachments) {
            if (![item isKindOfClass:[NSDictionary class]]) {
                continue;
            }
            NSDictionary *att = (NSDictionary *)item;
            NSString *name = [att[@"name"] isKindOfClass:[NSString class]] ? att[@"name"] : @"attachment";
            id fileNameVal = att[@"fileName"];
            NSString *fileName = [fileNameVal isKindOfClass:[NSString class]] ? fileNameVal : nil;
            if (fileName.length == 0) {
                fileName = name;
            }
            id mime = att[@"mimeType"];
            NSString *mimeType = [mime isKindOfClass:[NSString class]] ? (NSString *)mime : nil;

            id pathVal = att[@"path"];
            if ([pathVal isKindOfClass:[NSString class]] && [(NSString *)pathVal length] > 0) {
                NSData *fileData = [NSData dataWithContentsOfFile:(NSString *)pathVal];
                if (!fileData) {
                    continue;
                }
                BugseeAttachment *attachment = [BugseeAttachment attachmentWithName:name filename:fileName data:fileData];
                if (attachment) {
                    BugseeBridgeSetAttachmentMimeTypeIfNeeded(attachment, mimeType);
                    [report setAttachment:attachment];
                }
                continue;
            }

            NSData *data = nil;
            id b64 = att[@"dataBase64"];
            // An empty string is valid data (an empty attachment); only a missing or undecodable payload is skipped.
            if ([b64 isKindOfClass:[NSString class]]) {
                data = [[NSData alloc] initWithBase64EncodedString:(NSString *)b64 options:0];
            }
            id text = att[@"text"];
            if (!data && [text isKindOfClass:[NSString class]]) {
                data = [(NSString *)text dataUsingEncoding:NSUTF8StringEncoding];
            }
            if (!data) {
                continue;
            }
            BugseeAttachment *attachment = [BugseeAttachment attachmentWithName:name filename:fileName data:data];
            if (attachment) {
                BugseeBridgeSetAttachmentMimeTypeIfNeeded(attachment, mimeType);
                [report setAttachment:attachment];
            }
        }
    }
}

// The simulator slice of the SDK ships without the crash reporter, so native crashes, hang detection, logError and
// managed exceptions produce nothing there (bugsee-cocoa#241; from 7.0.0-beta7 the SDK also logs a line of its own, this
// one stays because the managed side shows it in the Unity log). Said once per process, at the first launch.
#if BUGSEE_UNITY_TESTS
static int gSimulatorWarningCount = 0;
#endif

static void BugseeWarnIfExceptionsNotFiled(void)
{
#if TARGET_OS_SIMULATOR || TARGET_OS_MACCATALYST
    static dispatch_once_t once;
    dispatch_once(&once, ^{
#if BUGSEE_UNITY_TESTS
        gSimulatorWarningCount++;
#endif
        NSLog(@"[Bugsee] Running on the simulator: crashes, hangs and exceptions from C# are not reported here, "
              @"only from a device. Test them on a physical device.");
    });
#endif
}

extern "C" {

// 0 where the SDK files no crash or exception report (simulator, Mac Catalyst), 1 otherwise.
int _bugsee_exceptions_filed(void)
{
#if TARGET_OS_SIMULATOR || TARGET_OS_MACCATALYST
    return 0;
#else
    return 1;
#endif
}

typedef void (*BugseeLaunchStartedFn)(int token, int success);

static BugseeStartedBlock BugseeStartedBlockFor(int token, BugseeLaunchStartedFn started)
{
    return ^(BOOL success) {
        started(token, success ? 1 : 0);
    };
}

// With a started callback (the Task-returning launch), the SDK's answer goes back with the caller's token; the
// dictionary goes through +[BugseeOptions optionsFrom:] because only the BugseeOptions variant takes a block.
void _bugsee_launch(const char *appToken, const char *optionsJson, int startedToken, BugseeLaunchStartedFn started)
{
    BugseeWarnIfExceptionsNotFiled();
    NSDictionary *dict = nil;
    if (optionsJson) {
        id parsed = BugseeDeserializeJson(optionsJson);
        if ([parsed isKindOfClass:[NSDictionary class]]) {
            dict = parsed;
        }
    }
    if (!started) {
        [Bugsee launchWithToken:BugseeNSString(appToken) andOptions:dict];
        return;
    }
    [Bugsee launchWithToken:BugseeNSString(appToken)
                    options:[BugseeOptions optionsFrom:dict]
                    started:BugseeStartedBlockFor(startedToken, started)];
}

void _bugsee_relaunch(const char *optionsJson, int startedToken, BugseeLaunchStartedFn started)
{
    BugseeWarnIfExceptionsNotFiled();
    NSDictionary *dict = nil;
    if (optionsJson) {
        id parsed = BugseeDeserializeJson(optionsJson);
        if ([parsed isKindOfClass:[NSDictionary class]]) {
            dict = parsed;
        }
    }
    if (!started) {
        [Bugsee relaunchWithDictionaryOptions:dict];
        return;
    }
    [Bugsee relaunchWithOptions:[BugseeOptions optionsFrom:dict] started:BugseeStartedBlockFor(startedToken, started)];
}

typedef void (*BugseeStopCompletionFn)(int token);

// Stop is asynchronous; the completion runs once teardown has finished, with the caller's token so the
// managed side can match it to the right Stop call.
void _bugsee_stop(int token, BugseeStopCompletionFn completion)
{
    if (!completion) {
        [Bugsee stop:nil];
        return;
    }
    [Bugsee stop:^{
        completion(token);
    }];
}

// BugseeStatus raw values: Stopped 0, Launching 1, Launched 2, Stopping 3.
int _bugsee_get_status(void)
{
    return (int)[Bugsee sharedInstance].status;
}

void _bugsee_start_blackout(void)
{
    [Bugsee startBlackout];
}

void _bugsee_end_blackout(void)
{
    [Bugsee endBlackout];
}

// The SDK's own blackout state, not a managed shadow of it. A plain BOOL read, like the status above:
// callable from any thread.
int _bugsee_is_blackout(void)
{
    return [Bugsee isBlackout] ? 1 : 0;
}

void _bugsee_log(const char *message, int level, int requiresFiltering)
{
    [Bugsee log:BugseeNSString(message) level:(BugseeLogLevel)level requiresFiltering:requiresFiltering != 0];
}

void _bugsee_trace(const char *name, const char *valueJson)
{
    id value = valueJson ? BugseeDeserializeJson(valueJson) : nil;
    if (!value) {
        value = BugseeNSString(valueJson);
    }
    [Bugsee trace:BugseeNSString(name) value:value];
}

void _bugsee_event(const char *name, const char *paramsJson)
{
    if (paramsJson) {
        id params = BugseeDeserializeJson(paramsJson);
        if ([params isKindOfClass:[NSDictionary class]]) {
            [Bugsee event:BugseeNSString(name) params:params];
            return;
        }
    }
    [Bugsee event:BugseeNSString(name)];
}

// Honoured keys: skipFrames (number, as on Android) and, since iOS SDK 7.2.0, videoIncluded (a boolean; false leaves
// the video out of the report). labels, includeVideo and mergingRules have no counterpart in the SDK: a logged
// exception takes no labels (a report handler cannot tell which report is the exception's, so none are attached
// rather than risk a wrong report) and has no merging rules besides skipFrames; includeVideo is an older name that the
// SDK does not read (videoIncluded is). The domain is owned by the wrapper (the exception name), so a caller-supplied
// one is ignored, as on Android.
static NSDictionary *BugseeExceptionOptionsDict(const char *optionsJson)
{
    id parsed = BugseeDeserializeJson(optionsJson);
    return [parsed isKindOfClass:[NSDictionary class]] ? parsed : nil;
}

static NSInteger BugseeExceptionSkipFrames(NSDictionary *options)
{
    id skipFrames = options[@"skipFrames"];
    // A JSON true or false parses to an NSNumber too, but is not a frame count.
    if (![skipFrames isKindOfClass:[NSNumber class]] || CFGetTypeID((__bridge CFTypeRef)skipFrames) == CFBooleanGetTypeID()) {
        return 0;
    }
    return [skipFrames integerValue];
}

// The options dictionary handed to +logException:reason:options:completion: (iOS SDK 7.2.0): the wrapper's domain, the
// checked skipFrames, and videoIncluded as C# sent it (the SDK reads only a boolean there and logs anything else).
// Nothing else goes in.
static NSDictionary *BugseeExceptionSdkOptions(NSDictionary *options, NSString *domain)
{
    NSMutableDictionary *sdk = [NSMutableDictionary dictionary];
    sdk[BugseeReportOptionDomain] = domain;
    sdk[BugseeReportOptionSkipFrames] = @(BugseeExceptionSkipFrames(options));
    id video = options[@"videoIncluded"];
    if (video && video != [NSNull null]) {
        sdk[BugseeReportOptionVideoIncluded] = video;
    }
    return sdk;
}

// What happens once the SDK has made the report for a managed upload: the fence check, the report fields applied, the
// callback (1) and then the upload through `upload`. Every refusal answers callback(0, uploadId) and uploads nothing.
// Split from the upload export so the tests can drive it with a report and a recording `upload`.
static void BugseeFinishManagedReportUpload(BugseeExtendedReport *_Nullable report,
                                            NSString *jsonCopy,
                                            uint64_t uploadId,
                                            uint64_t uploadFence,
                                            BugseeManagedReportCreateCallback callback,
                                            void (^upload)(BugseeExtendedReport *))
{
    if (!BugseeManagedReportUploadStillActive(uploadId, uploadFence)) {
        if (callback) {
            callback(0, uploadId);
        }
        return;
    }
    if (!report) {
        if (callback) {
            callback(0, uploadId);
        }
        return;
    }
    NSDictionary *dict = BugseeDeserializeJson(jsonCopy.UTF8String);
    if (![dict isKindOfClass:[NSDictionary class]]) {
        if (callback) {
            callback(0, uploadId);
        }
        return;
    }
    BugseeBridgeApplyExtendedReportDict(report, dict);
    if (!BugseeManagedReportUploadStillActive(uploadId, uploadFence)) {
        if (callback) {
            callback(0, uploadId);
        }
        return;
    }
    if (callback) {
        callback(1, uploadId);
    }
    if (BugseeManagedReportUploadStillActive(uploadId, uploadFence)) {
        upload(report);
    }
}

#if BUGSEE_UNITY_TESTS
static int gDroppedOptionsWarningCount = 0;
#endif

void _bugsee_logException(const char *name, const char *reason, bool handled, const char *optionsJson)
{
    NSString *finalName = BugseeNSString(name) ?: @"UnityManagedException";
    NSString *finalReason = BugseeNSString(reason) ?: @"";
    if (handled) {
        NSDictionary *options = BugseeExceptionOptionsDict(optionsJson);
        if (options[@"labels"] || options[@"includeVideo"] || options[@"mergingRules"]) {
            static dispatch_once_t droppedOnce;
            dispatch_once(&droppedOnce, ^{
#if BUGSEE_UNITY_TESTS
                gDroppedOptionsWarningCount++;
#endif
                NSLog(@"[Bugsee] LogException options labels, includeVideo and mergingRules are ignored by this iOS SDK (a logged exception takes no labels and has no merging rules; to leave the video out, set videoIncluded to false).");
            });
        }
        [Bugsee logException:finalName
                      reason:finalReason
                     options:BugseeExceptionSdkOptions(options, finalName)
                  completion:nil];
    } else {
        // The SDK has no options on the unhandled path.
        [Bugsee logUnhandledException:finalName reason:finalReason completion:nil];
    }
}

#if BUGSEE_UNITY_TESTS
int _bugsee_test_simulator_warning_count(void) { return gSimulatorWarningCount; }
int _bugsee_test_dropped_options_warning_count(void) { return gDroppedOptionsWarningCount; }
// Applies a report dictionary to a fresh extended report and describes the attachments the SDK kept, as
// "<count>|<name>:<bytes>:<mimeType or ->|...".
const char *_bugsee_test_apply_extended_attachments(const char *json)
{
    NSDictionary *d = BugseeDeserializeJson(json);
    BugseeExtendedReport *report = [BugseeExtendedReport new];
    if (![d isKindOfClass:[NSDictionary class]] || !report) return NULL;
    BugseeBridgeApplyExtendedReportDict(report, d);
    NSMutableString *summary = [NSMutableString stringWithFormat:@"%lu", (unsigned long)report.attachments.count];
    for (BugseeAttachment *a in report.attachments) {
        NSString *mime = [a respondsToSelector:@selector(mimeType)] ? [(id)a mimeType] : nil;
        [summary appendFormat:@"|%@:%lu:%@", a.name, (unsigned long)a.data.length, mime.length > 0 ? mime : @"-"];
    }
    return strdup(summary.UTF8String);
}
// The videoIncluded of a fresh extended report after a report dictionary is applied: 1 or 0.
int _bugsee_test_apply_extended_video(const char *json)
{
    BugseeExtendedReport *report = [BugseeExtendedReport new];
    BugseeBridgeApplyExtendedReportDict(report, BugseeDeserializeJson(json));
    return report.videoIncluded ? 1 : 0;
}
// Runs the end of a managed upload against a fresh report with a recording upload step (no SDK launch needed), and returns
// the calls in order, "cb<success>:<token>" and "up", joined by "," and then "|<summary>|<labels>" of the uploaded report
// ("|-" when nothing was uploaded).
static NSMutableArray<NSString *> *gTestUploadSequence = nil;
static void BugseeTestUploadCallback(int succeeded, uint64_t token)
{
    [gTestUploadSequence addObject:[NSString stringWithFormat:@"cb%d:%llu", succeeded, (unsigned long long)token]];
}
const char *_bugsee_test_finish_managed_upload(const char *json, int withReport, uint64_t uploadId, uint64_t uploadFence)
{
    gTestUploadSequence = [NSMutableArray array];
    __block NSString *uploaded = @"-";
    BugseeExtendedReport *report = withReport ? [BugseeExtendedReport new] : nil;
    BugseeFinishManagedReportUpload(report, json ? [NSString stringWithUTF8String:json] : @"", uploadId, uploadFence,
                                    BugseeTestUploadCallback, ^(BugseeExtendedReport *ready) {
        [gTestUploadSequence addObject:@"up"];
        uploaded = [NSString stringWithFormat:@"%@|%@", ready.summary ?: @"-", [ready.labels componentsJoinedByString:@","] ?: @"-"];
    });
    return strdup([NSString stringWithFormat:@"%@|%@", [gTestUploadSequence componentsJoinedByString:@","], uploaded].UTF8String);
}
// The current upload fence, so a test can start an upload that is still active.
uint64_t _bugsee_test_managed_upload_fence(void)
{
    @synchronized (gManagedReportUploadLock) { return gManagedReportUploadFence; }
}
const char *_bugsee_test_exception_options(const char *optionsJson)
{
    NSDictionary *d = BugseeExceptionOptionsDict(optionsJson);
    if (!d) return NULL;
    NSString *summary = [NSString stringWithFormat:@"skipFrames=%ld", (long)BugseeExceptionSkipFrames(d)];
    return strdup(summary.UTF8String);
}
// The SDK options dictionary a logged exception passes, as sorted JSON (its keys and the kinds of their values).
const char *_bugsee_test_exception_sdk_options(const char *optionsJson)
{
    NSDictionary *sdk = BugseeExceptionSdkOptions(BugseeExceptionOptionsDict(optionsJson), @"UnityManagedException");
    NSData *data = [NSJSONSerialization dataWithJSONObject:sdk options:NSJSONWritingSortedKeys error:nil];
    return data ? strdup([[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding].UTF8String) : NULL;
}
#endif

// 1: LogException's labels, includeVideo and mergingRules options have no counterpart in the SDK (7.0.0-beta7 and later).
int _bugsee_exception_options_dropped(void)
{
    return 1;
}

void _bugsee_test_crash(void)
{
    [Bugsee testCrash];
}

static NSArray<NSString *> *BugseeLabelsFromJson(const char *labelsJson)
{
    if (!labelsJson) {
        return nil;
    }
    id parsed = BugseeDeserializeJson(labelsJson);
    if (![parsed isKindOfClass:[NSArray class]]) {
        return nil;
    }
    NSMutableArray<NSString *> *out = [NSMutableArray array];
    for (id item in (NSArray *)parsed) {
        if ([item isKindOfClass:[NSString class]]) {
            [out addObject:item];
        } else if (item) {
            [out addObject:[item description]];
        }
    }
    return out.count > 0 ? out : nil;
}

static char *BugseeCopyUTF8(NSString *string)
{
    if (!string) {
        return NULL;
    }
    const char *utf8 = string.UTF8String;
    if (!utf8) {
        return NULL;
    }
    return strdup(utf8);
}

// An omitted severity (0 on the wire, BugseeSeverityLevel starts at 1) is the SDK default, the
// ReportingDefaultBugPriority option; +getLaunchOptions merges the SDK defaults under the launch options.
static BugseeSeverityLevel BugseeDefaultBugSeverity(void)
{
    id value = [Bugsee getLaunchOptions][BugseeOptionReportingDefaultBugPriority];
    NSInteger level = [value respondsToSelector:@selector(integerValue)] ? [value integerValue] : 0;
    return (level >= BugseeSeverityLow && level <= BugseeSeverityBlocker) ? (BugseeSeverityLevel)level : BugseeSeverityHigh;
}

#if BUGSEE_UNITY_TESTS
// The tests record which SDK overload a report entry point chose and the severity it passed (0: none).
static const char *gLastReportOverload = NULL;
static int gLastReportSeverity = 0;
#define BUGSEE_NOTE_REPORT_CALL(overload, severityPassed) \
    do { gLastReportOverload = (overload); gLastReportSeverity = (int)(severityPassed); } while (0)
int _bugsee_test_default_bug_severity(void) { return (int)BugseeDefaultBugSeverity(); }
const char *_bugsee_test_last_report_overload(void) { return gLastReportOverload; }
int _bugsee_test_last_report_severity(void) { return gLastReportSeverity; }
#else
#define BUGSEE_NOTE_REPORT_CALL(overload, severityPassed) ((void)0)
#endif

void _bugsee_show_report(const char *summary, const char *description, int severity, const char *labelsJson)
{
    NSString *summaryStr = summary ? [NSString stringWithUTF8String:summary] : nil;
    NSString *descriptionStr = description ? [NSString stringWithUTF8String:description] : nil;
    NSString *labelsStr = labelsJson ? [NSString stringWithUTF8String:labelsJson] : nil;
    BugseeRunOnMain(^{
        NSArray<NSString *> *labels = BugseeLabelsFromJson(labelsStr.UTF8String);
        BOOL hasSeverity = severity > 0;
        if (summaryStr.length == 0 && descriptionStr.length == 0 && labels.count == 0 && !hasSeverity) {
            BUGSEE_NOTE_REPORT_CALL("showReportDialog", 0);
            [Bugsee showReportDialog];
        } else if (!hasSeverity && labels.count == 0) {
            BUGSEE_NOTE_REPORT_CALL("showReportDialogWithSummary:description:", 0);
            [Bugsee showReportDialogWithSummary:summaryStr ?: @"" description:descriptionStr ?: @""];
        } else {
            BUGSEE_NOTE_REPORT_CALL("showReportDialogWithSummary:description:severity:labels:",
                                    hasSeverity ? (BugseeSeverityLevel)severity : BugseeDefaultBugSeverity());
            [Bugsee showReportDialogWithSummary:summaryStr ?: @""
                                    description:descriptionStr ?: @""
                                       severity:hasSeverity ? (BugseeSeverityLevel)severity : BugseeDefaultBugSeverity()
                                         labels:labels];
        }
    });
}

// optionsJson: the per-call options of Bugsee.Upload (a JSON object, or NULL). The SDK reads only videoIncluded there
// (iOS SDK 7.2.0, BugseeReportOptionVideoIncluded) and logs a value of the wrong type; the dictionary goes as C# sent it.
void _bugsee_upload(const char *summary, const char *description, int severity, const char *labelsJson, const char *optionsJson)
{
    NSArray<NSString *> *labels = BugseeLabelsFromJson(labelsJson);
    NSString *summaryStr = BugseeNSString(summary) ?: @"";
    NSString *descriptionStr = BugseeNSString(description) ?: @"";
    id parsedOptions = optionsJson ? BugseeDeserializeJson(optionsJson) : nil;
    // A null value is no value, as on Android (whose bridge skips null entries) and in BugseeExceptionSdkOptions.
    NSMutableDictionary *options = nil;
    if ([parsedOptions isKindOfClass:[NSDictionary class]]) {
        options = [NSMutableDictionary dictionary];
        [(NSDictionary *)parsedOptions enumerateKeysAndObjectsUsingBlock:^(id key, id value, BOOL *stop) {
            (void)stop;
            if (value != [NSNull null]) options[key] = value;
        }];
        if (options.count == 0) options = nil;
    }
    if (options) {
        BUGSEE_NOTE_REPORT_CALL("uploadWithSummary:description:severity:labels:options:",
                                severity > 0 ? (BugseeSeverityLevel)severity : BugseeDefaultBugSeverity());
        [Bugsee uploadWithSummary:summaryStr
                      description:descriptionStr
                         severity:severity > 0 ? (BugseeSeverityLevel)severity : BugseeDefaultBugSeverity()
                           labels:labels
                          options:options];
        return;
    }
    if (severity <= 0 && labels.count == 0) {
        BUGSEE_NOTE_REPORT_CALL("uploadWithSummary:description:", 0);
        [Bugsee uploadWithSummary:summaryStr description:descriptionStr];
        return;
    }
    BUGSEE_NOTE_REPORT_CALL("uploadWithSummary:description:severity:labels:",
                            severity > 0 ? (BugseeSeverityLevel)severity : BugseeDefaultBugSeverity());
    [Bugsee uploadWithSummary:summaryStr
                  description:descriptionStr
                     severity:severity > 0 ? (BugseeSeverityLevel)severity : BugseeDefaultBugSeverity()
                       labels:labels];
}

// NSJSONSerialization throws on anything outside the JSON types (NSDate, NSData, blocks, non-string keys,
// NaN), and launch options can hold such values, so a value it cannot take crosses as its description.
static id BugseeJsonSafe(id value, int depth)
{
    if (!value || value == [NSNull null] || depth > 16) {
        return [NSNull null];
    }
    if ([value isKindOfClass:[NSString class]]) {
        return value;
    }
    if ([value isKindOfClass:[NSNumber class]]) {
        double d = [value doubleValue];
        return (isnan(d) || isinf(d)) ? [NSNull null] : value;
    }
    if ([value isKindOfClass:[NSDictionary class]]) {
        NSMutableDictionary *out = [NSMutableDictionary dictionaryWithCapacity:[value count]];
        [value enumerateKeysAndObjectsUsingBlock:^(id key, id obj, BOOL *stop) {
            NSString *name = [key isKindOfClass:[NSString class]] ? key : [key description];
            out[name] = BugseeJsonSafe(obj, depth + 1);
        }];
        return out;
    }
    if ([value isKindOfClass:[NSArray class]] || [value isKindOfClass:[NSSet class]]) {
        NSMutableArray *out = [NSMutableArray arrayWithCapacity:[value count]];
        for (id item in value) {
            [out addObject:BugseeJsonSafe(item, depth + 1)];
        }
        return out;
    }
    return [value description];
}

char *_bugsee_get_launch_options(void)
{
    NSDictionary *options = [Bugsee getLaunchOptions];
    id safe = BugseeJsonSafe(options, 0);
    if (![safe isKindOfClass:[NSDictionary class]] || ![NSJSONSerialization isValidJSONObject:safe]) {
        return NULL;
    }
    NSData *data = [NSJSONSerialization dataWithJSONObject:safe options:0 error:nil];
    NSString *json = data ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
    return BugseeCopyUTF8(json);
}

char *_bugsee_get_host_launch_options(void)
{
    id safe = BugseeJsonSafe([Bugsee getHostLaunchOptions], 0);
    if (![safe isKindOfClass:[NSDictionary class]] || ![NSJSONSerialization isValidJSONObject:safe]) {
        return NULL;
    }
    NSData *data = [NSJSONSerialization dataWithJSONObject:safe options:0 error:nil];
    NSString *json = data ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
    return BugseeCopyUTF8(json);
}

void _bugsee_notify(const char *title, const char *body, int severity, const char *fieldsJson, int urgent)
{
    NSString *titleStr = BugseeNSString(title);
    if (titleStr.length == 0) {
        return;
    }
    NSMutableDictionary<NSString *, NSString *> *fields = nil;
    id parsed = BugseeDeserializeJson(fieldsJson);
    if ([parsed isKindOfClass:[NSDictionary class]]) {
        fields = [NSMutableDictionary dictionary];
        [parsed enumerateKeysAndObjectsUsingBlock:^(id key, id obj, BOOL *stop) {
            if ([key isKindOfClass:[NSString class]] && [obj isKindOfClass:[NSString class]]) {
                fields[key] = obj;
            }
        }];
    }
    [Bugsee notifyWithTitle:titleStr
                       body:BugseeNSString(body)
                   severity:(BugseeSeverityLevel)severity
                     fields:fields
                     urgent:urgent != 0];
}

// APM spans are live SDK objects, so managed code holds them by id. An entry lives from the span's creation until
// _bugsee_span_release, which the managed wrapper calls exactly once after finishing the span (and its finalizer
// calls for a span that was dropped unfinished). Ids start at 1 and are never reused; 0 means "no span".
static NSMutableDictionary<NSNumber *, id<BGSSpan>> *BugseeSpanRegistry(void)
{
    static NSMutableDictionary<NSNumber *, id<BGSSpan>> *registry;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        registry = [NSMutableDictionary dictionary];
    });
    return registry;
}

static int64_t BugseeRegisterSpan(id<BGSSpan> span)
{
    if (!span) {
        return 0;
    }
    static int64_t nextId = 0;
    NSMutableDictionary<NSNumber *, id<BGSSpan>> *registry = BugseeSpanRegistry();
    @synchronized (registry) {
        int64_t spanId = ++nextId;
        registry[@(spanId)] = span;
        return spanId;
    }
}

static id<BGSSpan> BugseeLookupSpan(int64_t spanId)
{
    NSMutableDictionary<NSNumber *, id<BGSSpan>> *registry = BugseeSpanRegistry();
    @synchronized (registry) {
        return registry[@(spanId)];
    }
}

int64_t _bugsee_start_transaction(const char *name, const char *operation, const char *attributesJson)
{
    NSString *nameStr = BugseeNSString(name);
    NSString *operationStr = BugseeNSString(operation);
    if (nameStr.length == 0 || operationStr.length == 0) {
        return 0;
    }
    id parsed = BugseeDeserializeJson(attributesJson);
    NSDictionary *attributes = [parsed isKindOfClass:[NSDictionary class]] ? parsed : nil;
    return BugseeRegisterSpan([Bugsee startTransactionWithName:nameStr operation:operationStr attributes:attributes]);
}

int64_t _bugsee_span_start_child(int64_t spanId, const char *operation, const char *description)
{
    id<BGSSpan> span = BugseeLookupSpan(spanId);
    NSString *operationStr = BugseeNSString(operation);
    if (!span || operationStr.length == 0) {
        return 0;
    }
    return BugseeRegisterSpan([span startChildSpanWithOperation:operationStr description:BugseeNSString(description)]);
}

char *_bugsee_span_get_id(int64_t spanId)
{
    return BugseeCopyUTF8([BugseeLookupSpan(spanId) spanId]);
}

char *_bugsee_span_get_trace_id(int64_t spanId)
{
    return BugseeCopyUTF8([BugseeLookupSpan(spanId) traceId]);
}

void _bugsee_span_set_name(int64_t spanId, const char *name)
{
    NSString *nameStr = BugseeNSString(name);
    if (nameStr.length > 0) {
        [BugseeLookupSpan(spanId) setName:nameStr];
    }
}

void _bugsee_span_set_description(int64_t spanId, const char *description)
{
    [BugseeLookupSpan(spanId) setSpanDescription:BugseeNSString(description)];
}

void _bugsee_span_set_attribute(int64_t spanId, const char *key, const char *valueJson)
{
    NSString *keyStr = BugseeNSString(key);
    id value = valueJson ? BugseeDeserializeJson(valueJson) : nil;
    if (keyStr.length > 0 && value && value != [NSNull null]) {
        [BugseeLookupSpan(spanId) setAttribute:keyStr value:value];
    }
}

void _bugsee_span_set_status(int64_t spanId, int status)
{
    [BugseeLookupSpan(spanId) setStatus:(BGSSpanStatus)status];
}

void _bugsee_span_finish(int64_t spanId, int status)
{
    [BugseeLookupSpan(spanId) finishWithStatus:(BGSSpanStatus)status];
}

void _bugsee_span_release(int64_t spanId)
{
    NSMutableDictionary<NSNumber *, id<BGSSpan>> *registry = BugseeSpanRegistry();
    @synchronized (registry) {
        [registry removeObjectForKey:@(spanId)];
    }
}

void _bugsee_set_attribute(const char *key, const char *valueJson)
{
    id value = valueJson ? BugseeDeserializeJson(valueJson) : nil;
    if (!value) {
        value = BugseeNSString(valueJson);
    }
    if (!value) {
        return;
    }
    [Bugsee setAttribute:BugseeNSString(key) withValue:value];
}

// The SDK keeps the value's kind. Tag it for C# ("s:" string, "b:" bool 1/0, "i:" integer, "d:" floating
// point, "j:" JSON container) so a string "1", the number 1 and true stay distinguishable.
// locale:nil keeps the digits POSIX; C# parses them with the invariant culture.
static NSString *BugseeTaggedAttribute(id attr)
{
    NSString *wire = nil;
    if ([attr isKindOfClass:[NSString class]]) {
        wire = [@"s:" stringByAppendingString:attr];
    } else if ([attr isKindOfClass:[NSNumber class]]) {
        NSNumber *number = attr;
        char type = [number objCType][0];
        if (CFGetTypeID((__bridge CFTypeRef)number) == CFBooleanGetTypeID()) {
            wire = [[NSString alloc] initWithFormat:@"b:%d" locale:nil, [number boolValue] ? 1 : 0];
        } else if (type == 'f' || type == 'd') {
            wire = [[NSString alloc] initWithFormat:@"d:%.17g" locale:nil, [number doubleValue]];
        } else if (type == 'Q' || type == 'L') {
            wire = [[NSString alloc] initWithFormat:@"i:%llu" locale:nil, [number unsignedLongLongValue]];
        } else {
            wire = [[NSString alloc] initWithFormat:@"i:%lld" locale:nil, [number longLongValue]];
        }
    } else if (([attr isKindOfClass:[NSDictionary class]] || [attr isKindOfClass:[NSArray class]]) &&
               [NSJSONSerialization isValidJSONObject:attr]) {
        NSData *data = [NSJSONSerialization dataWithJSONObject:attr options:0 error:nil];
        NSString *json = data ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
        if (json) {
            wire = [@"j:" stringByAppendingString:json];
        }
    }
    return wire ?: [@"s:" stringByAppendingString:[attr description]];
}

char *_bugsee_get_attribute(const char *key)
{
    id attr = [Bugsee getAttribute:BugseeNSString(key)];
    if (!attr) {
        return NULL;
    }
    return BugseeCopyUTF8(BugseeTaggedAttribute(attr));
}

// A JSON object of attribute name to the tagged text _bugsee_get_attribute returns; "{}" when none are set.
char *_bugsee_get_all_attributes(void)
{
    NSDictionary *all = [Bugsee getAllAttributes];
    NSMutableDictionary *tagged = [NSMutableDictionary dictionary];
    for (id key in all) {
        if ([key isKindOfClass:[NSString class]] && all[key]) {
            tagged[key] = BugseeTaggedAttribute(all[key]);
        }
    }
    NSData *data = [NSJSONSerialization dataWithJSONObject:tagged options:0 error:nil];
    NSString *json = data ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
    return BugseeCopyUTF8(json ?: @"{}");
}

void _bugsee_clear_attribute(const char *key)
{
    [Bugsee clearAttribute:BugseeNSString(key)];
}

void _bugsee_clear_all_attributes(void)
{
    [Bugsee clearAllAttributes];
}

void _bugsee_set_email(const char *email)
{
    [Bugsee setUserIdentifier:BugseeNSString(email) ?: @""];
}

char *_bugsee_get_email(void)
{
    return BugseeCopyUTF8([Bugsee getUserIdentifier]);
}

void _bugsee_clear_email(void)
{
    [Bugsee clearUserIdentifier];
}

// The fingerprint of the BUGSEE_APP_TOKEN the build was made with, which the Xcode Run Script records as the
// BugseeBuildTokenFingerprint key of the app's Info.plist (see IosArchiveUploadScript); NULL when it recorded none.
char *_bugsee_build_token_fingerprint(void)
{
    id value = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"BugseeBuildTokenFingerprint"];
    if (![value isKindOfClass:[NSString class]] || [(NSString *)value length] == 0) {
        return NULL;
    }
    return BugseeCopyUTF8((NSString *)value);
}

float _bugsee_screen_scale(void)
{
    return (float)[UIScreen mainScreen].scale;
}

// Unity pixels per point of the interface (what the native view tree is measured in): Unity's own width over the screen's width
// in points, which follows the interface orientation. UIScreen.scale is not it on a device that renders at nativeScale (Plus,
// mini, Display Zoom) or when the render resolution is reduced. Falls back to the screen scale when either width is unusable.
float _bugsee_pixels_per_point(int unityPixelWidth)
{
    CGFloat points = [UIScreen mainScreen].bounds.size.width;
    if (unityPixelWidth > 0 && points > 0) return (float)((CGFloat)unityPixelWidth / points);
    return (float)[UIScreen mainScreen].scale;
}

static UIView *BugseeUnityFindView(UIView *view, int depth)
{
    if ([NSStringFromClass([view class]) hasPrefix:@"UnityView"]) return view;
    if (depth > 6) return nil;
    for (UIView *child in view.subviews) {
        UIView *found = BugseeUnityFindView(child, depth + 1);
        if (found) return found;
    }
    return nil;
}

// Unity's view and the window that holds it. Every window of every scene is searched (an iPad can show several scenes), so an
// unrelated key window is never taken for Unity's; only when no UnityView is found anywhere is the key window's root view used.
static __weak UIView *gBugseeUnityView; // the found view: the search runs again only when it is gone or detached

static UIView *BugseeUnityViewAndWindow(UIWindow **outWindow)
{
    UIView *cached = gBugseeUnityView;
    if (cached && cached.window) { *outWindow = cached.window; return cached; }
    UIApplication *app = [UIApplication sharedApplication];
    NSMutableArray<UIWindow *> *windows = [NSMutableArray array];
    for (UIScene *scene in app.connectedScenes)
        if ([scene isKindOfClass:[UIWindowScene class]]) [windows addObjectsFromArray:((UIWindowScene *)scene).windows];
    for (UIWindow *window in app.windows)
        if (![windows containsObject:window]) [windows addObject:window];
    UIWindow *keyWindow = nil;
    for (UIWindow *window in windows) {
        UIView *found = BugseeUnityFindView(window, 0);
        if (found) { gBugseeUnityView = found; *outWindow = window; return found; }
        if (window.isKeyWindow && !keyWindow) keyWindow = window;
    }
    if (!keyWindow || !keyWindow.rootViewController.view) return nil;
    *outWindow = keyWindow;
    return keyWindow.rootViewController.view;
}

// Where Unity's own view sits on the screen, in points with a top-left origin (x, y, width, height into outRect). Differs from
// UIScreen.bounds under iPad Split View, Slide Over and Stage Manager. Returns 0 when there is no window or view.
int _bugsee_unity_view_region(float *outRect)
{
    if (!outRect) return 0;
    UIWindow *window = nil;
    UIView *view = BugseeUnityViewAndWindow(&window);
    if (!view || !window) return 0;
    // Explicitly the screen's coordinate space (a window's own space leaves out its origin under Split View / Stage Manager).
    CGRect r = [view convertRect:view.bounds toCoordinateSpace:window.screen.coordinateSpace];
    if (r.size.width <= 0 || r.size.height <= 0) return 0;
    outRect[0] = (float)r.origin.x;
    outRect[1] = (float)r.origin.y;
    outRect[2] = (float)r.size.width;
    outRect[3] = (float)r.size.height;
    return 1;
}

// The size in points of the screen Unity's view is on (the main screen when it is not found), into outWH; 0 when unusable. The
// fallback surface when Unity's view region cannot be read. Points need no scale here: the managed side multiplies by the main
// screen's scale and the snapshot divides by it again.
int _bugsee_screen_points(float *outWH)
{
    if (!outWH) return 0;
    UIWindow *window = nil;
    UIView *view = BugseeUnityViewAndWindow(&window);
    CGSize size = (view && window ? window.screen : [UIScreen mainScreen]).bounds.size;
    if (size.width <= 0 || size.height <= 0) return 0;
    outWH[0] = (float)size.width;
    outWH[1] = (float)size.height;
    return 1;
}

void _bugsee_capture_view_hierarchy(void)
{
    [Bugsee captureViewHierarchy];
}

// Feedback is the optional BugseeFeedback package (github.com/bugsee/feedback-spm), linked only when the project opts
// in. The bridge looks it up by name at run time so it builds and runs without the package; its +load registers it with
// the core SDK. Nil when the package is not in the app.
// A Swift class is registered under its module-qualified name ("BugseeFeedback.BugseeFeedback"), not the plain name its
// generated header uses.
static Class BugseeFeedbackClass(void)
{
    Class type = NSClassFromString(@"BugseeFeedback.BugseeFeedback");
    return type != Nil ? type : NSClassFromString(@"BugseeFeedback");
}

static id BugseeFeedbackExt(void)
{
    Class type = BugseeFeedbackClass();
    if (type == Nil) return nil;
    id ext = [Bugsee ext:type];
    SEL registerSelector = NSSelectorFromString(@"register");
    if (ext == nil && [type respondsToSelector:registerSelector])
    {
        ((void (*)(id, SEL))objc_msgSend)(type, registerSelector);
        ext = [Bugsee ext:type];
    }
    return ext;
}

int _bugsee_feedback_available(void)
{
    return BugseeFeedbackExt() != nil ? 1 : 0;
}

// The app's own WKWebView (a native-plugin WebView), handed over as a pointer.
// The pointer must be a live Objective-C object: isKindOfClass: on a freed or non-ObjC pointer crashes, so only a valid object of
// another class is refused. UIKit and the SDK's view bookkeeping run on the main queue whichever thread C# calls from.
// +addSecureWebView: alone does NOT hide the view (it only lets the SDK hide secure areas inside the page), so the add also calls
// +addSecureView:, which is what masks it in the video (Android's addSecureWebView does both). Like every view the SDK is asked to
// hide, the mask is registered only while the SDK is launched.
static int BugseeSecureWebViewOp(void *view, BOOL add)
{
    if (view == NULL) return 0;
    __block int result = 0;
    void (^work)(void) = ^{
        id webView = (__bridge id)view;
        Class webKitClass = NSClassFromString(@"WKWebView");
        if (webKitClass == Nil || ![webView isKindOfClass:webKitClass]) return;
        if (add)
        {
            [Bugsee addSecureWebView:webView];
            [Bugsee addSecureView:(UIView *)webView];
        }
        else
        {
            [Bugsee removeSecureView:(UIView *)webView];
        }
        result = 1;
    };
    if ([NSThread isMainThread]) work();
    else dispatch_sync(dispatch_get_main_queue(), work);
    return result;
}

int _bugsee_add_secure_web_view(void *view)
{
    return BugseeSecureWebViewOp(view, YES);
}

int _bugsee_remove_secure_web_view(void *view)
{
    return BugseeSecureWebViewOp(view, NO);
}

void _bugsee_feedback_show(void)
{
    id ext = BugseeFeedbackExt();
    SEL selector = NSSelectorFromString(@"showFeedbackUI");
    if (ext != nil && [ext respondsToSelector:selector]) ((void (*)(id, SEL))objc_msgSend)(ext, selector);
}

void _bugsee_feedback_set_greeting(const char *message)
{
    id ext = BugseeFeedbackExt();
    SEL selector = NSSelectorFromString(@"setGreeting:");
    if (ext != nil && [ext respondsToSelector:selector])
        ((void (*)(id, SEL, id))objc_msgSend)(ext, selector, message ? [NSString stringWithUTF8String:message] : nil);
}

typedef void (*BugseeFeedbackReceivedFn)(const char *messagesJson);
typedef void (*BugseeFeedbackSentFn)(const char *message);

// The package's listener is a Swift @objc protocol the bridge cannot import, so this class adopts it at run time.
@interface BugseeUnityFeedbackListener : NSObject
@property (nonatomic) BugseeFeedbackReceivedFn received;
@property (nonatomic) BugseeFeedbackSentFn sent;
@end

@implementation BugseeUnityFeedbackListener
- (void)onNewMessagesReceived:(NSArray *)messages
{
    BugseeFeedbackReceivedFn received = self.received;
    if (received == NULL) return;
    NSData *data = [NSJSONSerialization dataWithJSONObject:@{ @"messages": messages ?: @[] } options:0 error:nil];
    NSString *json = data ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
    if (json != nil) received(json.UTF8String);
}

- (void)onNewMessageSent:(NSString *)message
{
    BugseeFeedbackSentFn sent = self.sent;
    if (sent != NULL && message != nil) sent(message.UTF8String);
}
@end

// The package holds its listener weakly: this keeps the one the wrapper installed alive.
static BugseeUnityFeedbackListener *sFeedbackListener;

// Both callbacks NULL clears the listener.
void _bugsee_feedback_set_listener(BugseeFeedbackReceivedFn received, BugseeFeedbackSentFn sent)
{
    id ext = BugseeFeedbackExt();
    SEL selector = NSSelectorFromString(@"setListener:");
    if (ext == nil || ![ext respondsToSelector:selector]) return;
    if (received == NULL && sent == NULL)
    {
        ((void (*)(id, SEL, id))objc_msgSend)(ext, selector, nil);
        sFeedbackListener = nil;
        return;
    }

    static dispatch_once_t once;
    dispatch_once(&once, ^{
        Protocol *protocol = NSProtocolFromString(@"BugseeFeedback.BugseeFeedbackListener");
        if (protocol == nil) protocol = NSProtocolFromString(@"BugseeFeedbackListener");
        if (protocol != nil) class_addProtocol([BugseeUnityFeedbackListener class], protocol);
    });
    BugseeUnityFeedbackListener *listener = [BugseeUnityFeedbackListener new];
    listener.received = received;
    listener.sent = sent;
    sFeedbackListener = listener;
    ((void (*)(id, SEL, id))objc_msgSend)(ext, selector, listener);
}

// Unity property name -> BugseeTheme property (the 7.x iOS theme API; there is no BGSAppearance object).
// Names with no row have no iOS equivalent and are skipped.
typedef struct {
    const char *name;
    const char *themeKey;
} BugseeThemeProperty;

static const BugseeThemeProperty kBugseeThemeProperties[] = {
    { "Report::ActionBarColor", "reportNavigationBarColor" },
    { "Report::EditTextBackgroundColor", "reportCellBackgroundColor" },
    { "Report::VersionColor", "reportVersionColor" },
    { "Report::TextColor", "reportTextColor" },
    { "Report::HintColor", "reportPlaceholderColor" },
    { "Report::BackgroundColor", "reportBackgroundColor" },
    { "Report::SummaryPlaceholder", "reportSummaryPlaceholder" },
    { "Report::DescriptionPlaceholder", "reportDescriptionPlaceholder" },
    { "Report::LabelsPlaceholder", "reportLabelsPlaceholder" },
    { "Report::EmailPlaceholder", "reportEmailPlaceholder" },
    { "Feedback::ActionBarColor", "feedbackBarsColor" },
    { "Feedback::BackgroundColor", "feedbackBackgroundColor" },
    { "Feedback::IncomingBubbleColor", "feedbackIncomingBubbleColor" },
    { "Feedback::OutgoingBubbleColor", "feedbackOutgoingBubbleColor" },
    { "Feedback::IncomingTextColor", "feedbackIncomingTextColor" },
    { "Feedback::OutgoingTextColor", "feedbackOutgoingTextColor" },
    { "Feedback::TitleTextColor", "feedbackTitleTextColor" },
    { "Feedback::EmailSkipTextColor", "feedbackEmailSkipColor" },
    { "Feedback::EmailBackgroundColor", "feedbackEmailBackgroundColor" },
    { "Feedback::EmailContinueNotActiveColor", "feedbackEmailContinueNotActiveColor" },
    { "Feedback::EmailContinueActiveColor", "feedbackEmailContinueActiveColor" },
    { "Feedback::InputTextColor", "feedbackInputTextColor" },
};

static NSString *BugseeThemeKey(NSString *name)
{
    for (size_t i = 0; i < sizeof(kBugseeThemeProperties) / sizeof(kBugseeThemeProperties[0]); i++) {
        if ([name isEqualToString:@(kBugseeThemeProperties[i].name)]) {
            return @(kBugseeThemeProperties[i].themeKey);
        }
    }
    static NSMutableSet<NSString *> *logged;
    @synchronized([Bugsee class]) {
        if (!logged) {
            logged = [NSMutableSet set];
        }
        if (name && ![logged containsObject:name]) {
            [logged addObject:name];
            NSLog(@"[Bugsee] Appearance property %@ has no iOS equivalent; skipped.", name);
        }
    }
    return nil;
}

// Theme properties are nonatomic and read on the main thread: run the access there.
static void BugseeThemeSync(dispatch_block_t block)
{
    if ([NSThread isMainThread]) {
        block();
    } else {
        dispatch_sync(dispatch_get_main_queue(), block);
    }
}

static int BugseeThemeSet(const char *propertyName, NSString *suffix, id value)
{
    NSString *key = BugseeThemeKey(BugseeNSString(propertyName));
    if (!key || ![key hasSuffix:suffix]) {
        return 0;
    }
    BugseeThemeSync(^{
        [[Bugsee getAppearance] setValue:value forKey:key];
    });
    return 1;
}

static id BugseeThemeGet(const char *propertyName, NSString *suffix)
{
    NSString *key = BugseeThemeKey(BugseeNSString(propertyName));
    if (!key || ![key hasSuffix:suffix]) {
        return nil;
    }
    __block id value = nil;
    BugseeThemeSync(^{
        value = [[Bugsee getAppearance] valueForKey:key];
    });
    return value;
}

// Return 1 when the property exists on iOS and the theme was updated.
int _bugsee_appearance_set_color(const char *propertyName, int r, int g, int b, int a)
{
    return BugseeThemeSet(propertyName, @"Color",
                          [UIColor colorWithRed:r / 255.0 green:g / 255.0 blue:b / 255.0 alpha:a / 255.0]);
}

char *_bugsee_appearance_get_color(const char *propertyName)
{
    UIColor *value = BugseeThemeGet(propertyName, @"Color");
    if (!value) {
        return NULL;
    }
    CGFloat r = 0, g = 0, b = 0, a = 0;
    if (![value getRed:&r green:&g blue:&b alpha:&a]) {
        return NULL;
    }
    NSString *hex = [NSString stringWithFormat:@"#%02lX%02lX%02lX%02lX",
                     lroundf(a * 255), lroundf(r * 255), lroundf(g * 255), lroundf(b * 255)];
    return BugseeCopyUTF8(hex);
}

// NULL restores the SDK's default text.
int _bugsee_appearance_set_string(const char *propertyName, const char *propertyValue)
{
    return BugseeThemeSet(propertyName, @"Placeholder", BugseeNSString(propertyValue));
}

char *_bugsee_appearance_get_string(const char *propertyName)
{
    return BugseeCopyUTF8(BugseeThemeGet(propertyName, @"Placeholder"));
}

void _bugsee_free(char *ptr)
{
    if (ptr) {
        free(ptr);
    }
}

// Deletes after the SDK is stopped, and reports the token back once the SDK says the wipe finished (its files
// are cleared on a background thread), so the managed side can hold a following Launch until then. scope picks how much is deleted (see the call). wiped is 1
// when the SDK reported the wipe done, 0 when it failed or never ran (the SDK did not finish stopping).
typedef void (*BugseeDeleteCompletionFn)(int token, int wiped);

#if BUGSEE_UNITY_TESTS
// The tests record which SDK delete form ran: 0 flag form NO, 1 flag form YES, 2 form without a flag, -1 none (invalid scope).
static int gLastDeleteForm = -1;
int _bugsee_test_last_delete_form(void) { return gLastDeleteForm; }
void _bugsee_test_reset_delete_form(void) { gLastDeleteForm = -1; }
#define BUGSEE_NOTE_DELETE_FORM(form) (gLastDeleteForm = (form))
#else
#define BUGSEE_NOTE_DELETE_FORM(form) ((void)0)
#endif

void _bugsee_delete_collected_data(int token, int scope, BugseeDeleteCompletionFn completion)
{
    // Only the three managed scopes (0, 1, 2) are valid; anything else deletes nothing and is reported as not wiped, never as a wider wipe.
    if (scope < 0 || scope > 2) {
        BugseeRunOnMain(^{
            if (completion) {
                completion(token, 0);
            }
        });
        return;
    }
    BugseeRunOnMain(^{
        void (^runDelete)(void) = ^{
            BugseeDeleteCollectedDataCompletionBlock done = ^(BOOL success) {
                if (completion) {
                    completion(token, success ? 1 : 0);
                }
            };
            // scope is the managed DeleteScope: 0 capture only, 1 capture and report snapshots, 2 everything. The flag
            // form keeps the report bundles waiting for upload; the form without a flag deletes everything Bugsee
            // collected (also the crashes not reported yet and the performance baselines).
            BUGSEE_NOTE_DELETE_FORM(scope);
            if (scope == 2) {
                [Bugsee deleteCollectedDataOnDevice:done];
            } else {
                [Bugsee deleteCollectedDataOnDevice:(scope == 1) completion:done];
            }
        };
        // Only a running SDK is stopped: on a stopped one the stop's block may land after a launch that follows
        // this call on the main thread, and the wipe would then be skipped.
        Bugsee *instance = [Bugsee sharedInstance];
        BugseeStatus status = instance != nil ? instance.status : BugseeStatusStopped;
        if (status == BugseeStatusStopping) {
            // A stop is already running (the managed side gave up waiting for it): a second [Bugsee stop:] could
            // land on a launch made after that, so wait for the stop that is running instead.
            // The block keeps itself alive across the delayed retries on purpose and drops the reference on its last pass.
            __block void (^waitForStopped)(int) = nil;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Warc-retain-cycles"
            waitForStopped = ^(int remainingTries) {
                if (instance.status == BugseeStatusStopping && remainingTries > 0) {
                    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(100 * NSEC_PER_MSEC)), dispatch_get_main_queue(), ^{
                        waitForStopped(remainingTries - 1);
                    });
                    return;
                }
                if (instance.status == BugseeStatusStopped) {
                    runDelete();
                } else if (completion) {
                    completion(token, 0);
                }
                waitForStopped = nil;
            };
#pragma clang diagnostic pop
            waitForStopped(100);
        } else if (status != BugseeStatusStopped) {
            [Bugsee stop:^{
                runDelete();
            }];
        } else {
            runDelete();
        }
    });
}

void _bugsee_invalidate_managed_report_uploads(void)
{
    @synchronized (gManagedReportUploadLock) {
        gManagedReportUploadFence++;
    }
}

void _bugsee_upload_managed_report(const char *reportJson,
                                   uint64_t uploadId,
                                   uint64_t uploadFence,
                                   BugseeManagedReportCreateCallback callback)
{
    if (!reportJson) {
        if (callback) {
            callback(0, uploadId);
        }
        return;
    }
    NSString *jsonCopy = [NSString stringWithUTF8String:reportJson];
    [Bugsee createReportWithCompletion:^(BugseeExtendedReport *_Nullable report) {
        BugseeFinishManagedReportUpload(report, jsonCopy, uploadId, uploadFence, callback,
                                        ^(BugseeExtendedReport *ready) { [Bugsee uploadReport:ready completion:nil]; });
    }];
}

} // extern "C"

#else // !BUGSEE_IOS_SDK

typedef void (*BugseeManagedReportCreateCallback)(int succeeded, uint64_t uploadToken);

extern "C" {

// Without the SDK nothing launches, so the simulator warning would only mislead.
int _bugsee_exceptions_filed(void) { return 1; }
typedef void (*BugseeLaunchStartedFn)(int token, int success);
void _bugsee_launch(const char *appToken, const char *optionsJson, int startedToken, BugseeLaunchStartedFn started)
{
    (void)appToken;
    (void)optionsJson;
    if (started) started(startedToken, 0);
}
void _bugsee_relaunch(const char *optionsJson, int startedToken, BugseeLaunchStartedFn started)
{
    (void)optionsJson;
    if (started) started(startedToken, 0);
}
typedef void (*BugseeStopCompletionFn)(int token);
void _bugsee_stop(int token, BugseeStopCompletionFn completion) { if (completion) completion(token); }
int _bugsee_get_status(void) { return 0; }
void _bugsee_start_blackout(void) {}
void _bugsee_end_blackout(void) {}
int _bugsee_is_blackout(void) { return 0; }
void _bugsee_log(const char *message, int level, int requiresFiltering) { (void)message; (void)level; (void)requiresFiltering; }
void _bugsee_trace(const char *name, const char *valueJson) { (void)name; (void)valueJson; }
void _bugsee_event(const char *name, const char *paramsJson) { (void)name; (void)paramsJson; }
void _bugsee_logException(const char *name, const char *reason, bool handled, const char *optionsJson) { (void)name; (void)reason; (void)handled; (void)optionsJson; }
void _bugsee_test_crash(void) {}
int _bugsee_exception_options_dropped(void) { return 0; }
void _bugsee_show_report(const char *summary, const char *description, int severity, const char *labelsJson) { (void)summary; (void)description; (void)severity; (void)labelsJson; }
void _bugsee_upload(const char *summary, const char *description, int severity, const char *labelsJson, const char *optionsJson) { (void)summary; (void)description; (void)severity; (void)labelsJson; (void)optionsJson; }
char *_bugsee_get_launch_options(void) { return NULL; }
char *_bugsee_get_host_launch_options(void) { return NULL; }
void _bugsee_notify(const char *title, const char *body, int severity, const char *fieldsJson, int urgent) { (void)title; (void)body; (void)severity; (void)fieldsJson; (void)urgent; }
int64_t _bugsee_start_transaction(const char *name, const char *operation, const char *attributesJson) { (void)name; (void)operation; (void)attributesJson; return 0; }
int64_t _bugsee_span_start_child(int64_t spanId, const char *operation, const char *description) { (void)spanId; (void)operation; (void)description; return 0; }
char *_bugsee_span_get_id(int64_t spanId) { (void)spanId; return NULL; }
char *_bugsee_span_get_trace_id(int64_t spanId) { (void)spanId; return NULL; }
void _bugsee_span_set_name(int64_t spanId, const char *name) { (void)spanId; (void)name; }
void _bugsee_span_set_description(int64_t spanId, const char *description) { (void)spanId; (void)description; }
void _bugsee_span_set_attribute(int64_t spanId, const char *key, const char *valueJson) { (void)spanId; (void)key; (void)valueJson; }
void _bugsee_span_set_status(int64_t spanId, int status) { (void)spanId; (void)status; }
void _bugsee_span_finish(int64_t spanId, int status) { (void)spanId; (void)status; }
void _bugsee_span_release(int64_t spanId) { (void)spanId; }
void _bugsee_set_attribute(const char *key, const char *valueJson) { (void)key; (void)valueJson; }
char *_bugsee_get_attribute(const char *key) { (void)key; return NULL; }
char *_bugsee_get_all_attributes(void) { return NULL; }
void _bugsee_clear_attribute(const char *key) { (void)key; }
void _bugsee_clear_all_attributes(void) {}
void _bugsee_set_email(const char *email) { (void)email; }
char *_bugsee_get_email(void) { return NULL; }
void _bugsee_clear_email(void) {}
char *_bugsee_build_token_fingerprint(void) { return NULL; }
float _bugsee_screen_scale(void) { return 1.f; }
float _bugsee_pixels_per_point(int unityPixelWidth) { (void)unityPixelWidth; return 1.f; }
int _bugsee_unity_view_region(float *outRect) { (void)outRect; return 0; }
int _bugsee_screen_points(float *outWH) { (void)outWH; return 0; }
void _bugsee_set_secure_buffer(int display, int *packed, int packedLength)
{
    (void)display;
    (void)packed;
    (void)packedLength;
}
void _bugsee_capture_view_hierarchy(void) {}
int _bugsee_feedback_available(void) { return 0; }
int _bugsee_add_secure_web_view(void *view) { (void)view; return 0; }
int _bugsee_remove_secure_web_view(void *view) { (void)view; return 0; }
void _bugsee_feedback_show(void) {}
void _bugsee_feedback_set_greeting(const char *message) { (void)message; }
typedef void (*BugseeFeedbackReceivedFn)(const char *messagesJson);
typedef void (*BugseeFeedbackSentFn)(const char *message);
void _bugsee_feedback_set_listener(BugseeFeedbackReceivedFn received, BugseeFeedbackSentFn sent) { (void)received; (void)sent; }
int _bugsee_appearance_set_color(const char *propertyName, int r, int g, int b, int a) { (void)propertyName; (void)r; (void)g; (void)b; (void)a; return 0; }
char *_bugsee_appearance_get_color(const char *propertyName) { (void)propertyName; return NULL; }
int _bugsee_appearance_set_string(const char *propertyName, const char *propertyValue) { (void)propertyName; (void)propertyValue; return 0; }
char *_bugsee_appearance_get_string(const char *propertyName) { (void)propertyName; return NULL; }
void _bugsee_free(char *ptr) { (void)ptr; }
typedef void (*BugseeDeleteCompletionFn)(int token, int wiped);
void _bugsee_delete_collected_data(int token, int scope, BugseeDeleteCompletionFn completion) { if (completion) completion(token, 0); }
void _bugsee_invalidate_managed_report_uploads(void) {}
void _bugsee_upload_managed_report(const char *reportJson,
                                   uint64_t uploadId,
                                   uint64_t uploadFence,
                                   BugseeManagedReportCreateCallback callback)
{
    (void)reportJson;
    (void)uploadId;
    (void)uploadFence;
    if (callback) {
        callback(0, uploadId);
    }
}

}

#endif
