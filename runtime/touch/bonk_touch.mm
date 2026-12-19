// bonk_touch.mm: on-screen touch controls for the iOS app.
//
// A transparent view on top of Unity's view. While the game is in mouse-look gameplay (it locked or hid the cursor,
// see bonk_input.cpp) it shows a floating joystick on the left and action buttons on the right, and claims the touches
// that land on them. Every other touch falls through to Unity's view, where touches act as the mouse: dragging on the
// right turns the camera, and menus are tapped as usual. Outside gameplay the view is hidden and claims nothing.
//
// The controls press keys on a virtual keyboard (bonk_input.cpp), using the default PC bindings: WASD to move, Space
// to jump, Left Ctrl to slide, E to interact, Escape to pause, Tab (held) for the map.
#import <QuartzCore/QuartzCore.h>
#import <UIKit/UIKit.h>
#include <cmath>

extern "C" void bonk_input_set_key(int key, bool down);
extern "C" void bonk_input_release_all();
extern "C" bool bonk_input_gameplay();
extern "C" void bonk_input_default_frame_rate();
extern "C" UIView* UnityGetGLView();

namespace
{
// UnityEngine.KeyCode values.
enum : int
{
    kTab = 9,
    kEscape = 27,
    kSpace = 32,
    kA = 97,
    kD = 100,
    kE = 101,
    kS = 115,
    kW = 119,
    kLeftControl = 306,
};

constexpr CGFloat kStickRadius = 62;  // how far the knob travels
constexpr CGFloat kKnobRadius = 28;
constexpr CGFloat kDeadZone = 0.22;   // fraction of kStickRadius
constexpr CGFloat kDiagonal = 0.383;  // sin(22.5°): eight directions
constexpr CGFloat kStickZone = 0.45;  // left part of the screen that starts the joystick
constexpr CGFloat kHitSlop = 14;

UIView* Circle(CGFloat radius, CGFloat fill, CGFloat border)
{
    UIView* v = [[UIView alloc] initWithFrame:CGRectMake(0, 0, radius * 2, radius * 2)];
    v.userInteractionEnabled = NO;
    v.layer.cornerRadius = radius;
    v.layer.borderWidth = 2;
    v.layer.borderColor = [UIColor colorWithWhite:1 alpha:border].CGColor;
    v.backgroundColor = [UIColor colorWithWhite:0 alpha:fill];
    return v;
}
} // namespace

@interface BonkTouchButton : NSObject
@property(nonatomic) int key;
@property(nonatomic) CGFloat radius;
@property(nonatomic, strong) UIView* view;
@property(nonatomic, strong) UITouch* touch;
@end

@implementation BonkTouchButton
@end

@interface BonkTouchOverlay : UIView
@end

@implementation BonkTouchOverlay
{
    NSArray<BonkTouchButton*>* _buttons;
    BonkTouchButton* _pause;
    BonkTouchButton* _map;
    UIView* _stickBase;
    UIView* _stickKnob;
    UITouch* _stickTouch;
    CGPoint _stickCenter;
    bool _up, _down, _left, _right;
    bool _active;
    CADisplayLink* _poll;
}

- (BonkTouchButton*)addButton:(int)key label:(NSString*)label radius:(CGFloat)radius fontSize:(CGFloat)fontSize
{
    BonkTouchButton* b = [BonkTouchButton new];
    b.key = key;
    b.radius = radius;
    b.view = Circle(radius, 0.28, 0.55);
    UILabel* text = [[UILabel alloc] initWithFrame:b.view.bounds];
    text.text = label;
    text.textAlignment = NSTextAlignmentCenter;
    text.textColor = [UIColor colorWithWhite:1 alpha:0.9];
    text.font = [UIFont systemFontOfSize:fontSize weight:UIFontWeightBold];
    text.adjustsFontSizeToFitWidth = YES;
    [b.view addSubview:text];
    [self addSubview:b.view];
    return b;
}

- (instancetype)initWithFrame:(CGRect)frame
{
    if (!(self = [super initWithFrame:frame])) return nil;
    self.backgroundColor = UIColor.clearColor;
    self.multipleTouchEnabled = YES;
    self.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    self.hidden = YES;

    _stickBase = Circle(kStickRadius + kKnobRadius * 0.5, 0.18, 0.35);
    _stickKnob = Circle(kKnobRadius, 0.35, 0.7);
    [self addSubview:_stickBase];
    [self addSubview:_stickKnob];

    _buttons = @[
        [self addButton:kSpace label:@"JUMP" radius:46 fontSize:16],
        [self addButton:kLeftControl label:@"SLIDE" radius:36 fontSize:13],
        [self addButton:kE label:@"E" radius:28 fontSize:18],
        (_pause = [self addButton:kEscape label:@"II" radius:20 fontSize:14]),
        (_map = [self addButton:kTab label:@"MAP" radius:20 fontSize:10]),
    ];

    _poll = [CADisplayLink displayLinkWithTarget:self selector:@selector(poll)];
    _poll.preferredFramesPerSecond = 20;
    [_poll addToRunLoop:NSRunLoop.mainRunLoop forMode:NSRunLoopCommonModes];
    return self;
}

- (void)layoutSubviews
{
    [super layoutSubviews];
    CGSize s = self.bounds.size;
    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat right = s.width - safe.right, bottom = s.height - MAX(safe.bottom, 8);
    _buttons[0].view.center = CGPointMake(right - 78, bottom - 78);   // jump
    _buttons[1].view.center = CGPointMake(right - 186, bottom - 50);  // slide
    _buttons[2].view.center = CGPointMake(right - 52, bottom - 186);  // interact
    _pause.view.center = CGPointMake(s.width * 0.5 + 110, MAX(safe.top, 6) + 30);
    _map.view.center = CGPointMake(s.width * 0.5 + 160, MAX(safe.top, 6) + 30); // hold to show the map
    if (!_stickTouch) [self resetStick];
}

- (CGPoint)restingStickCenter
{
    CGSize s = self.bounds.size;
    return CGPointMake(self.safeAreaInsets.left + 120, s.height - MAX(self.safeAreaInsets.bottom, 8) - 105);
}

- (void)resetStick
{
    _stickCenter = [self restingStickCenter];
    _stickBase.center = _stickCenter;
    _stickKnob.center = _stickCenter;
    _stickBase.alpha = 0.45;
    _stickKnob.alpha = 0.45;
    [self setDirectionsUp:false down:false left:false right:false];
}

- (void)setDirectionsUp:(bool)up down:(bool)down left:(bool)left right:(bool)right
{
    if (up != _up) bonk_input_set_key(kW, _up = up);
    if (down != _down) bonk_input_set_key(kS, _down = down);
    if (left != _left) bonk_input_set_key(kA, _left = left);
    if (right != _right) bonk_input_set_key(kD, _right = right);
}

- (void)poll
{
    bool active = bonk_input_gameplay();
    if (active == _active) return;
    _active = active;
    self.hidden = !active;
    if (!active)
    {
        // Leaving gameplay (menu, level-up, pause): let go of everything so no key stays held.
        _stickTouch = nil;
        for (BonkTouchButton* b in _buttons) [self release:b];
        [self resetStick];
        bonk_input_release_all();
    }
}

- (BonkTouchButton*)buttonAt:(CGPoint)p
{
    for (BonkTouchButton* b in _buttons)
        if (hypot(p.x - b.view.center.x, p.y - b.view.center.y) <= b.radius + kHitSlop) return b;
    return nil;
}

- (bool)inStickZone:(CGPoint)p
{
    return p.x < self.bounds.size.width * kStickZone;
}

// Claim only touches on our controls; everything else goes to Unity's view underneath.
- (UIView*)hitTest:(CGPoint)p withEvent:(UIEvent*)event
{
    if (!_active || self.hidden) return nil;
    return [self buttonAt:p] || [self inStickZone:p] ? self : nil;
}

- (void)press:(BonkTouchButton*)b touch:(UITouch*)t
{
    b.touch = t;
    b.view.backgroundColor = [UIColor colorWithWhite:1 alpha:0.35];
    bonk_input_set_key(b.key, true);
}

- (void)release:(BonkTouchButton*)b
{
    if (!b.touch) return;
    b.touch = nil;
    b.view.backgroundColor = [UIColor colorWithWhite:0 alpha:0.28];
    bonk_input_set_key(b.key, false);
}

- (void)moveStick:(CGPoint)p
{
    CGFloat dx = p.x - _stickCenter.x, dy = p.y - _stickCenter.y, len = hypot(dx, dy);
    if (len > kStickRadius)
    {
        // Drag the base along so reversing direction responds at once.
        _stickCenter.x += dx * (len - kStickRadius) / len;
        _stickCenter.y += dy * (len - kStickRadius) / len;
        dx = p.x - _stickCenter.x, dy = p.y - _stickCenter.y, len = kStickRadius;
    }
    _stickBase.center = _stickCenter;
    _stickKnob.center = CGPointMake(_stickCenter.x + dx, _stickCenter.y + dy);
    if (len < kDeadZone * kStickRadius)
    {
        [self setDirectionsUp:false down:false left:false right:false];
        return;
    }
    CGFloat ux = dx / len, uy = -dy / len;
    [self setDirectionsUp:uy > kDiagonal down:uy < -kDiagonal left:ux < -kDiagonal right:ux > kDiagonal];
}

- (void)touchesBegan:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event
{
    if (!_active) return;
    for (UITouch* t in touches)
    {
        CGPoint p = [t locationInView:self];
        if (BonkTouchButton* b = [self buttonAt:p])
        {
            if (!b.touch) [self press:b touch:t];
        }
        else if (!_stickTouch && [self inStickZone:p])
        {
            _stickTouch = t;
            _stickCenter = p;
            _stickBase.alpha = 1;
            _stickKnob.alpha = 1;
            [self moveStick:p];
        }
    }
}

- (void)touchesMoved:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event
{
    if (!_active) return;
    for (UITouch* t in touches)
        if (t == _stickTouch) [self moveStick:[t locationInView:self]];
}

- (void)touchesEnded:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event
{
    for (UITouch* t in touches)
    {
        if (t == _stickTouch)
        {
            _stickTouch = nil;
            [self resetStick];
        }
        for (BonkTouchButton* b in _buttons)
            if (b.touch == t) [self release:b];
    }
}

- (void)touchesCancelled:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event
{
    [self touchesEnded:touches withEvent:event];
}
@end

static BonkTouchOverlay* g_overlay;

static void Attach()
{
    if (g_overlay) return;
    UIView* unity = UnityGetGLView();
    if (!unity)
    {
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC / 2), dispatch_get_main_queue(), ^{ Attach(); });
        return;
    }
    // Unity's view takes touches exclusively, which would keep the joystick and a camera drag from working together.
    unity.exclusiveTouch = NO;
    bonk_input_default_frame_rate();
    g_overlay = [[BonkTouchOverlay alloc] initWithFrame:unity.bounds];
    [unity addSubview:g_overlay];
    NSLog(@"[bonk] touch controls ready");
}

/// Adds the overlay once Unity's view exists (called from main before UIApplicationMain).
extern "C" void bonk_touch_install()
{
    [NSNotificationCenter.defaultCenter addObserverForName:UIApplicationDidBecomeActiveNotification object:nil
                                                     queue:NSOperationQueue.mainQueue
                                                usingBlock:^(NSNotification*) { Attach(); }];
}
