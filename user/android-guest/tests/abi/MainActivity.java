package org.rbt.abi;

import android.app.Activity;
import android.graphics.Color;
import android.os.Bundle;
import android.util.DisplayMetrics;
import android.util.Log;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;

public final class MainActivity extends Activity implements View.OnClickListener {
    private static final String LOG_TAG = "RbtAbi";
    private static final int FIRST_CHALLENGE = 17;
    private static final int SECOND_CHALLENGE = 29;

    static {
        System.loadLibrary("rbtprobe");
    }

    private Button button;
    private int challenge = FIRST_CHALLENGE;

    /** Returns (ABI tag << 16) | (n*n + 31*n + ABI bias). */
    private static native int compute(int n);

    @Override
    protected void onCreate(Bundle state) {
        super.onCreate(state);
        button = new Button(this);
        button.setAllCaps(false);
        button.setGravity(Gravity.CENTER);
        button.setTextColor(Color.WHITE);
        button.setBackgroundColor(Color.BLACK);
        // Scale to the display so five lines fit at 640x360 whatever its density.
        DisplayMetrics display = getResources().getDisplayMetrics();
        button.setTextSize(TypedValue.COMPLEX_UNIT_PX,
                Math.min(display.widthPixels / 20f, display.heightPixels / 11f));
        button.setText(getPackageName() + "\nchallenge " + challenge + "\nTap to run native code");
        button.setOnClickListener(this);
        setContentView(button);
    }

    @Override
    public void onClick(View view) {
        int packed = compute(challenge);
        int tag = packed >>> 16;
        int result = packed & 0xffff;

        String abi;
        int bias;
        if (tag == 1) {
            abi = "arm64-v8a";
            bias = 7;
        } else if (tag == 2) {
            abi = "x86_64";
            bias = 11;
        } else {
            fail("unknown ABI tag " + tag);
            return;
        }
        if (result != challenge * challenge + 31 * challenge + bias) {
            fail(abi + " wrong result " + result);
            return;
        }

        Log.i(LOG_TAG, "package=" + getPackageName() + " abi=" + abi
                + " challenge=" + challenge + " result=" + result);
        int next = challenge == FIRST_CHALLENGE ? SECOND_CHALLENGE : FIRST_CHALLENGE;
        button.setText(getPackageName() + "\nABI " + abi + "\nchallenge " + challenge
                + "\nresult " + result + "\nTap for challenge " + next);
        challenge = next;
    }

    private void fail(String reason) {
        Log.e(LOG_TAG, "FAILED challenge=" + challenge + ": " + reason);
        button.setText(getPackageName() + "\nFAILED\nchallenge " + challenge + "\n" + reason);
    }
}
