#import "Touches.h"

@interface XCPointerEventPath : NSObject
- (instancetype)initForTouchAtPoint:(CGPoint)point offset:(double)offset;
- (void)moveToPoint:(CGPoint)point atOffset:(double)offset;
- (void)liftUpAtOffset:(double)offset;
@end

@interface XCSynthesizedEventRecord : NSObject
- (instancetype)initWithName:(NSString *)name;
- (void)addPointerEventPath:(XCPointerEventPath *)path;
- (BOOL)synthesizeWithError:(NSError **)error;
@end

BOOL DragTwoFingers(NSArray<NSValue *> *points, double rest, NSError **error) {
    XCSynthesizedEventRecord *record = [[NSClassFromString(@"XCSynthesizedEventRecord") alloc] initWithName:@"two fingers"];
    for (int finger = 0; finger < 2; finger++) {
        double dx = finger ? 15 : -15, t = finger * 0.03;   // real fingers never land at the same moment
        CGPoint p = points[0].CGPointValue;
        XCPointerEventPath *path = [[NSClassFromString(@"XCPointerEventPath") alloc] initForTouchAtPoint:CGPointMake(p.x + dx, p.y) offset:t];
        t = 0.1;
        for (NSUInteger i = 1; i < points.count; i++) {
            CGPoint to = points[i].CGPointValue;
            for (int k = 1; k <= 20; k++)
                [path moveToPoint:CGPointMake(p.x + (to.x - p.x) * k / 20 + dx, p.y + (to.y - p.y) * k / 20) atOffset:t += 0.02];
            p = to;
        }
        [path liftUpAtOffset:t + rest];
        [record addPointerEventPath:path];
    }
    return [record synthesizeWithError:error];
}
