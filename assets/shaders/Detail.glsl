// SPDX-License-Identifier: GPL-3.0-or-later
//!HOOK LUMA
//!BIND HOOKED
//!DESC Aurora detail (limited luma)
vec4 hook() {
    vec4 pix = HOOKED_tex(HOOKED_pos);
    float a = HOOKED_texOff(vec2(1,0)).r;
    float b = HOOKED_texOff(vec2(-1,0)).r;
    float c = HOOKED_texOff(vec2(0,1)).r;
    float d = HOOKED_texOff(vec2(0,-1)).r;
    float lo = min(min(a,b), min(c,d));
    float hi = max(max(a,b), max(c,d));
    float edge = max(hi,pix.r) - min(lo,pix.r);
    float laplace = pix.r - .25*(a+b+c+d);
    float weight = .42*smoothstep(.014,.084,edge)*(1.-.71*smoothstep(.19,.52,edge));
    float correction = clamp(laplace*weight,-.024,.024);
    pix.r = clamp(pix.r+correction, max(.0,min(lo,pix.r)-.004), min(1.,max(hi,pix.r)+.004));
    return pix;
}
