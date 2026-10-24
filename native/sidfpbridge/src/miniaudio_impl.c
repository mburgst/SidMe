// The single translation unit that compiles miniaudio's implementation. The
// MA_NO_* feature switches come from CMakeLists.txt and apply target-wide, so
// this file and audio_output.cpp always agree on the configuration.
#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"
