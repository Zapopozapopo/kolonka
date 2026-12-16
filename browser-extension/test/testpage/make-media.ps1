# Generates the test media (gitignored): 30 s, 720p30 H.264 video with a white flash for 100 ms at every full second,
# and a separate AAC track with a 1 kHz beep for 100 ms at every full second (fragmented MP4, like DASH).
# Needs ffmpeg:  winget install Gyan.FFmpeg
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
ffmpeg -y -v error -f lavfi -i "testsrc2=s=1280x720:r=30:d=30,drawbox=x=0:y=0:w=iw:h=ih:color=white:t=fill:enable='lt(mod(t,1),0.1)'" -c:v libx264 -profile:v main -pix_fmt yuv420p -g 30 -keyint_min 30 -sc_threshold 0 -movflags frag_keyframe+empty_moov+default_base_moof video.mp4
ffmpeg -y -v error -f lavfi -i "aevalsrc='0.5*sin(2*PI*1000*t)*lt(mod(t,1),0.1)':s=48000:d=30" -c:a aac -b:a 128k -frag_duration 1000000 -movflags empty_moov+default_base_moof audio.mp4
