#import <XCTest/XCTest.h>

/// Two fingers side by side, moved along `points` (screen coordinates) with a rest at the end.
/// XCUITest has no public way to do this, so it uses the event classes inside XCTest (only in this test).
BOOL DragTwoFingers(NSArray<NSValue *> *points, double rest, NSError **error);
