#pragma once
// HTTP API and web page (port 80), see docs/HARDWARE.md.
void httpBegin();
void httpPoll();   // call from the main loop: handles one waiting request
