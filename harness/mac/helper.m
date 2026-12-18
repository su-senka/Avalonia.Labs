// Looks at Notification Center independently of the Labs code under test, and stands in for the user where CI has none.
#import <Foundation/Foundation.h>
#import <UserNotifications/UserNotifications.h>
#import <objc/runtime.h>
#import <objc/message.h>

static UNUserNotificationCenter* C(void){ return UNUserNotificationCenter.currentNotificationCenter; }

// Nobody can answer the permission prompt on CI. Add the provisional option to every request, Labs' included:
// provisional authorization is granted without a prompt and notifications go quietly to Notification Center.
void h_ci_provisional(void){
  SEL s=@selector(requestAuthorizationWithOptions:completionHandler:);
  Method m=class_getInstanceMethod(UNUserNotificationCenter.class, s);
  typedef void(*F)(id,SEL,UNAuthorizationOptions,id); F orig=(F)method_getImplementation(m);
  method_setImplementation(m, imp_implementationWithBlock(^(id self, UNAuthorizationOptions o, id h){ orig(self, s, o|UNAuthorizationOptionProvisional, h); }));
}

// Make every addNotificationRequest fail, like macOS does when the user turns notifications off for the app.
void h_fail_add(void){
  SEL s=@selector(addNotificationRequest:withCompletionHandler:);
  Method m=class_getInstanceMethod(UNUserNotificationCenter.class, s);
  method_setImplementation(m, imp_implementationWithBlock(^(id self, id request, void(^h)(NSError*)){
    NSError* e=[NSError errorWithDomain:UNErrorDomain code:UNErrorCodeNotificationsNotAllowed userInfo:@{NSLocalizedDescriptionKey:@"harness: add refused"}];
    dispatch_async(dispatch_get_global_queue(0,0), ^{ if(h) h(e); });
  }));
}

int h_auth_status(void){
  __block int r=-1; dispatch_semaphore_t s=dispatch_semaphore_create(0);
  [C() getNotificationSettingsWithCompletionHandler:^(UNNotificationSettings* st){ r=(int)st.authorizationStatus; dispatch_semaphore_signal(s); }];
  dispatch_semaphore_wait(s, dispatch_time(DISPATCH_TIME_NOW, 5*NSEC_PER_SEC)); return r;
}

static NSArray<UNNotification*>* Delivered(void){
  __block NSArray* d=nil; dispatch_semaphore_t s=dispatch_semaphore_create(0);
  [C() getDeliveredNotificationsWithCompletionHandler:^(NSArray* n){ d=n; dispatch_semaphore_signal(s); }];
  dispatch_semaphore_wait(s, dispatch_time(DISPATCH_TIME_NOW, 5*NSEC_PER_SEC)); return d;
}

int h_delivered_count(void){ NSArray* d=Delivered(); return d ? (int)d.count : -1; }

// Comma separated identifiers, written to buf.
void h_delivered_ids(char* buf, int len){
  NSMutableArray* a=[NSMutableArray new]; for(UNNotification* n in Delivered()) [a addObject:n.request.identifier];
  strlcpy(buf, [a componentsJoinedByString:@","].UTF8String, len);
}

void h_wipe(void){ [C() removeAllDeliveredNotifications]; [C() removeAllPendingNotificationRequests]; }

// Options of the registered category with this id, -1 if there's none.
long h_category_options(const char* ident){
  __block long r=-1; dispatch_semaphore_t s=dispatch_semaphore_create(0);
  NSString* want=@(ident);
  [C() getNotificationCategoriesWithCompletionHandler:^(NSSet<UNNotificationCategory*>* set){
    for(UNNotificationCategory* c in set) if([c.identifier isEqual:want]) r=(long)c.options;
    dispatch_semaphore_signal(s); }];
  dispatch_semaphore_wait(s, dispatch_time(DISPATCH_TIME_NOW, 5*NSEC_PER_SEC)); return r;
}

// Hands the current delegate (Labs') the response macOS sends when the user clears a notification.
// UNNotificationResponse has no public initializer; this uses the private factory, so it's for tests only.
// 1 sent, 0 no such delivered notification, -1 the factory isn't there.
int h_send_response(const char* ident, const char* action){
  SEL f=NSSelectorFromString(@"responseWithNotification:actionIdentifier:");
  if(![UNNotificationResponse respondsToSelector:f]) return -1;
  UNNotification* target=nil; for(UNNotification* n in Delivered()) if([n.request.identifier isEqual:@(ident)]) target=n;
  if(!target) return 0;
  UNNotificationResponse* r=((id(*)(id,SEL,id,id))objc_msgSend)(UNNotificationResponse.class, f, target, @(action));
  id<UNUserNotificationCenterDelegate> d=C().delegate;
  dispatch_sync(dispatch_get_main_queue(), ^{ [d userNotificationCenter:C() didReceiveNotificationResponse:r withCompletionHandler:^{}]; });
  return 1;
}
