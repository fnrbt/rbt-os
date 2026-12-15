# webcam guest side (busybox sh): run the fakeusb UVC checks on both cameras.
# Each camera's output is fenced by "@@cam PROFILE begin/end" for the host.
for p in b751 c270; do
    echo "@@cam $p begin"
    if [ $p = b751 ]; then
        CAPS="MJPG 1280 720 30 15,YUYV 640 480 30 15,YUYV 320 180 30 10,@2 GREY 640 360 15 10"
    else
        CAPS="YUYV 640 480 30 15,MJPG 640 480 30 15,MJPG 1280 720 30 10,YUYV 160 120 30 10"
    fi
    PROFILE=$p TESTS="enum formats capture controls" CAPS="$CAPS" HOSTCTL=0 sh /bin/uvc_guest.sh
    echo "@@cam $p end"
done
