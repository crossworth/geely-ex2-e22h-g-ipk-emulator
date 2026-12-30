#include <dlfcn.h>
#include <stdlib.h>

typedef struct _snd_pcm snd_pcm_t;
typedef struct _snd_pcm_hw_params snd_pcm_hw_params_t;
typedef struct _snd_mixer snd_mixer_t;
typedef unsigned long pcm_frame_count;
typedef long pcm_frames;

// Cluster_Audio_Process plays one PCM stream at a time.
static snd_pcm_t *playback;
static pcm_frames (*write_frames)(snd_pcm_t *, const void *, pcm_frame_count);
static pcm_frame_count period_frames;
static pcm_frame_count frames_in_period;
static int has_samples;
static int pcm_format;
static unsigned int pcm_channels;

int snd_pcm_hw_params(snd_pcm_t *pcm, snd_pcm_hw_params_t *params)
{
    int (*configure)(snd_pcm_t *, snd_pcm_hw_params_t *) = dlsym(RTLD_NEXT, "snd_pcm_hw_params");
    int (*set_period)(snd_pcm_t *, snd_pcm_hw_params_t *, pcm_frame_count *, int *) =
        dlsym(RTLD_NEXT, "snd_pcm_hw_params_set_period_size_near");
    int (*get_period)(const snd_pcm_hw_params_t *, pcm_frame_count *, int *) =
        dlsym(RTLD_NEXT, "snd_pcm_hw_params_get_period_size");
    int (*get_format)(const snd_pcm_hw_params_t *, int *) =
        dlsym(RTLD_NEXT, "snd_pcm_hw_params_get_format");
    int (*get_channels)(const snd_pcm_hw_params_t *, unsigned int *) =
        dlsym(RTLD_NEXT, "snd_pcm_hw_params_get_channels");
    pcm_frame_count size = 512;
    int direction = 0;
    set_period(pcm, params, &size, &direction);
    int result = configure(pcm, params);
    playback = NULL;
    if (result >= 0 && get_period(params, &period_frames, NULL) == 0 && period_frames &&
        get_format(params, &pcm_format) == 0 && get_channels(params, &pcm_channels) == 0) {
        playback = pcm;
        frames_in_period = 0;
        has_samples = 0;
    }
    return result;
}

pcm_frames snd_pcm_writei(snd_pcm_t *pcm, const void *samples, pcm_frame_count count)
{
    if (!write_frames)
        write_frames = dlsym(RTLD_NEXT, "snd_pcm_writei");
    pcm_frames result = write_frames(pcm, samples, count);
    if (pcm == playback && result > 0) {
        frames_in_period = (frames_in_period + result) % period_frames;
        has_samples = 1;
    }
    return result;
}

int snd_pcm_prepare(snd_pcm_t *pcm)
{
    int (*prepare)(snd_pcm_t *) = dlsym(RTLD_NEXT, "snd_pcm_prepare");
    int result = prepare(pcm);
    if (pcm == playback && result == 0) {
        frames_in_period = 0;
        has_samples = 0;
    }
    return result;
}

int snd_pcm_drain(snd_pcm_t *pcm)
{
    int (*drain)(snd_pcm_t *) = dlsym(RTLD_NEXT, "snd_pcm_drain");
    if (pcm == playback && has_samples) {
        long (*frames_to_bytes)(snd_pcm_t *, pcm_frames) = dlsym(RTLD_NEXT, "snd_pcm_frames_to_bytes");
        int (*set_silence)(int, void *, unsigned int) = dlsym(RTLD_NEXT, "snd_pcm_format_set_silence");
        pcm_frame_count tail = period_frames * 2 - frames_in_period;
        long bytes = frames_to_bytes(pcm, tail);
        void *silence = bytes > 0 ? malloc(bytes) : NULL;
        // Complete the last VirtIO period and give the host one silent period to drain.
        if (silence && set_silence(pcm_format, silence, tail * pcm_channels) == 0)
            write_frames(pcm, silence, tail);
        free(silence);
        frames_in_period = 0;
        has_samples = 0;
    }
    return drain(pcm);
}

int snd_mixer_close(snd_mixer_t *mixer)
{
    // The original program may close an absent Arkmicro mixer after playing.
    int (*close_mixer)(snd_mixer_t *) = dlsym(RTLD_NEXT, "snd_mixer_close");
    return mixer ? close_mixer(mixer) : 0;
}
