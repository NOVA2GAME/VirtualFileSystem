#ifndef VFS_TEST_COMMON_INCLUDED
#define VFS_TEST_COMMON_INCLUDED
fixed4 VFSApplyColor(fixed4 sampleColor, fixed4 tint)
{
    return sampleColor * tint;
}
#endif
