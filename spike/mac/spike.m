// Exploratory checks of what UNUserNotificationCenter does on a CI runner, where nobody can answer a prompt.
// spike <case>: prints one result line per step, prefixed with the case.
#import <AppKit/AppKit.h>
#import <UserNotifications/UserNotifications.h>
#import <Security/Security.h>
#import <objc/message.h>

static const char* C;
static void L(NSString* s){ printf("[%s] %s\n", C, s.UTF8String); fflush(stdout); }
static UNUserNotificationCenter* NC(void){ return UNUserNotificationCenter.currentNotificationCenter; }

@interface D : NSObject<UNUserNotificationCenterDelegate> @end
@implementation D
- (void)userNotificationCenter:(UNUserNotificationCenter*)c willPresentNotification:(UNNotification*)n withCompletionHandler:(void(^)(UNNotificationPresentationOptions))h { h(UNNotificationPresentationOptionBanner|UNNotificationPresentationOptionList); }
- (void)userNotificationCenter:(UNUserNotificationCenter*)c didReceiveNotificationResponse:(UNNotificationResponse*)r withCompletionHandler:(void(^)(void))h { L([NSString stringWithFormat:@"delegate response id=%@ action=%@", r.notification.request.identifier, r.actionIdentifier]); h(); }
@end

static long Status(void){
  __block long r=-1; dispatch_semaphore_t s=dispatch_semaphore_create(0);
  [NC() getNotificationSettingsWithCompletionHandler:^(UNNotificationSettings* t){ r=t.authorizationStatus; dispatch_semaphore_signal(s); }];
  dispatch_semaphore_wait(s, dispatch_time(DISPATCH_TIME_NOW, 5*NSEC_PER_SEC)); return r;
}
static NSArray<UNNotification*>* Delivered(void){
  __block NSArray* r=nil; dispatch_semaphore_t s=dispatch_semaphore_create(0);
  [NC() getDeliveredNotificationsWithCompletionHandler:^(NSArray* n){ r=n; dispatch_semaphore_signal(s); }];
  dispatch_semaphore_wait(s, dispatch_time(DISPATCH_TIME_NOW, 5*NSEC_PER_SEC)); return r;
}
// Request and wait up to `secs`. Returns "granted", "denied: <error>" or "no answer".
static NSString* Request(UNAuthorizationOptions o, double secs){
  __block NSString* r=@"no answer"; dispatch_semaphore_t s=dispatch_semaphore_create(0);
  [NC() requestAuthorizationWithOptions:o completionHandler:^(BOOL ok, NSError* e){ r = ok ? @"granted" : [NSString stringWithFormat:@"denied: %@ (%ld)", e.localizedDescription, (long)e.code]; dispatch_semaphore_signal(s); }];
  dispatch_semaphore_wait(s, dispatch_time(DISPATCH_TIME_NOW, (int64_t)(secs*NSEC_PER_SEC))); return r;
}
static NSString* Post(NSString* ident){
  __block NSString* r=@"no answer"; dispatch_semaphore_t s=dispatch_semaphore_create(0);
  UNMutableNotificationContent* m=[UNMutableNotificationContent new]; m.title=@"spike"; m.body=ident; m.categoryIdentifier=@"default";
  [NC() addNotificationRequest:[UNNotificationRequest requestWithIdentifier:ident content:m trigger:nil] withCompletionHandler:^(NSError* e){ r = e ? e.localizedDescription : @"ok"; dispatch_semaphore_signal(s); }];
  dispatch_semaphore_wait(s, dispatch_time(DISPATCH_TIME_NOW, 5*NSEC_PER_SEC)); return r;
}
static NSString* Ids(void){ NSMutableArray* a=[NSMutableArray new]; for(UNNotification* n in Delivered()) [a addObject:n.request.identifier]; return [NSString stringWithFormat:@"%lu [%@]", (unsigned long)a.count, [a componentsJoinedByString:@","]]; }

static void Environment(void){
  NSString* bid = NSBundle.mainBundle.bundleIdentifier;
  NSURL* ls = bid ? [NSWorkspace.sharedWorkspace URLForApplicationWithBundleIdentifier:bid] : nil;
  SecCodeRef self = NULL; OSStatus valid = SecCodeCopySelf(kSecCSDefaultFlags, &self);
  if (valid == errSecSuccess) { valid = SecCodeCheckValidity(self, kSecCSDefaultFlags, NULL); CFRelease(self); }
  L([NSString stringWithFormat:@"env bundle=%@ path=%@ launchservices=%@ signatureValid=%d (%d) os=%@", bid, NSBundle.mainBundle.bundlePath, ls.path ?: @"(none)", valid == errSecSuccess, (int)valid, NSProcessInfo.processInfo.operatingSystemVersionString]);
}

int main(int argc, char** argv){ @autoreleasepool {
  C = argc > 1 ? argv[1] : "default";
  [NSApplication sharedApplication]; [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
  static D* d; d=[D new]; NC().delegate=d;
  [NC() setNotificationCategories:[NSSet setWithObject:[UNNotificationCategory categoryWithIdentifier:@"default" actions:@[] intentIdentifiers:@[] options:UNNotificationCategoryOptionCustomDismissAction]]];
  NSString* c = @(C);
  dispatch_async(dispatch_get_global_queue(0,0), ^{
    Environment();
    L([NSString stringWithFormat:@"status at start=%ld", Status()]);
    if ([c isEqual:@"provisional"]) {
      L([NSString stringWithFormat:@"request provisional: %@ status=%ld", Request(UNAuthorizationOptionProvisional|UNAuthorizationOptionAlert, 10), Status()]);
      L([NSString stringWithFormat:@"request alert after provisional: %@ status=%ld", Request(UNAuthorizationOptionAlert, 10), Status()]);
      L([NSString stringWithFormat:@"post a: %@, post b: %@", Post(@"spike.a"), Post(@"spike.b")]);
      [NSThread sleepForTimeInterval:2]; L([NSString stringWithFormat:@"delivered after post: %@", Ids()]);
      [NC() removeDeliveredNotificationsWithIdentifiers:@[@"spike.a"]]; [NSThread sleepForTimeInterval:2]; L([NSString stringWithFormat:@"delivered after removeDelivered(a): %@", Ids()]);
      [NC() removeAllDeliveredNotifications]; [NSThread sleepForTimeInterval:2]; L([NSString stringWithFormat:@"delivered after removeAll: %@", Ids()]);
      // Can a dismiss response be made without a user? Private API, harness use only.
      L(@"post c"); Post(@"spike.c"); [NSThread sleepForTimeInterval:2];
      UNNotification* n = Delivered().firstObject;
      SEL sel = NSSelectorFromString(@"responseWithNotification:actionIdentifier:");
      L([NSString stringWithFormat:@"UNNotificationResponse responds to %@: %d, delivered for it: %@", NSStringFromSelector(sel), [UNNotificationResponse respondsToSelector:sel], n.request.identifier]);
      if (n && [UNNotificationResponse respondsToSelector:sel]) {
        UNNotificationResponse* r = ((id(*)(id,SEL,id,id))objc_msgSend)([UNNotificationResponse class], sel, n, UNNotificationDismissActionIdentifier);
        L([NSString stringWithFormat:@"made response: %@", r]);
        [d userNotificationCenter:NC() didReceiveNotificationResponse:r withCompletionHandler:^{}];
      }
      [NC() removeAllDeliveredNotifications];
    } else if ([c isEqual:@"two-alert"]) {
      __block int done=0;
      for (int i=1;i<=2;i++) [NC() requestAuthorizationWithOptions:UNAuthorizationOptionAlert completionHandler:^(BOOL ok, NSError* e){ L([NSString stringWithFormat:@"concurrent alert #%d: ok=%d error=%@ (%ld)", i, ok, e.localizedDescription, (long)e.code]); done++; }];
      for (int t=0;t<20 && done<2;t++) [NSThread sleepForTimeInterval:0.5];
      L([NSString stringWithFormat:@"after 10s: answers=%d status=%ld", done, Status()]);
    } else if ([c isEqual:@"two-provisional"]) {
      __block int done=0;
      for (int i=1;i<=2;i++) [NC() requestAuthorizationWithOptions:UNAuthorizationOptionAlert|UNAuthorizationOptionProvisional completionHandler:^(BOOL ok, NSError* e){ L([NSString stringWithFormat:@"concurrent provisional #%d: ok=%d error=%@ (%ld)", i, ok, e.localizedDescription, (long)e.code]); done++; }];
      for (int t=0;t<20 && done<2;t++) [NSThread sleepForTimeInterval:0.5];
      L([NSString stringWithFormat:@"after: answers=%d status=%ld", done, Status()]);
    } else {
      L([NSString stringWithFormat:@"request provisional: %@ status=%ld", Request(UNAuthorizationOptionProvisional|UNAuthorizationOptionAlert, 10), Status()]);
      L([NSString stringWithFormat:@"post: %@", Post(@"spike.x")]); [NSThread sleepForTimeInterval:2];
      L([NSString stringWithFormat:@"delivered: %@", Ids()]); [NC() removeAllDeliveredNotifications];
    }
    L(@"done");
    dispatch_async(dispatch_get_main_queue(), ^{ [NSApp terminate:nil]; });
  });
  [NSApp run]; } return 0; }
