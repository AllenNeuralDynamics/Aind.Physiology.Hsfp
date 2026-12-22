// Host test of the actual sketch's command handling and pin-edge sequence.
#include <algorithm>
#include <array>
#include <cassert>
#include <cstdint>
#include <cstdlib>
#include <sstream>
#include <string>
#include <vector>

#ifdef NDEBUG
#error "This smoke test requires assertions."
#endif

constexpr int LOW = 0, HIGH = 1, OUTPUT = 1;
constexpr uint32_t F_CPU_ACTUAL = 1000000;
constexpr uint32_t ARM_DEMCR_TRCENA = 1, ARM_DWT_CTRL_CYCCNTENA = 1;
uint32_t ARM_DEMCR = 0, ARM_DWT_CTRL = 0;
uint32_t fakeCycles = 0, fakeMillis = 0;
uint32_t millis() { return fakeMillis; }
#define ARM_DWT_CYCCNT (fakeCycles++)
#define HSFP_OPTION_A_BUILD_ID "0123456789abcdef0123456789abcdef01234567"

struct Edge {
    int pin;
    int value;
    uint32_t cycle;
};

std::vector<Edge> edges;
std::array<int, 32> pins;
void digitalWriteFast(int pin, int value) {
    if (pins[pin] != value) edges.push_back({pin, value, fakeCycles});
    pins[pin] = value;
    constexpr std::array<int, 5> laserPins{{2, 5, 12, 25, 29}};
    assert(std::count_if(laserPins.begin(), laserPins.end(),
                         [](int laser) { return pins[laser] == HIGH; }) <= 1);
}
void pinMode(int, int) {}
void delay(int) {}
void noInterrupts() {}
void interrupts() {}

struct IntervalTimer {
    unsigned int period = 0;
    void priority(int) {}
    bool begin(void (*)(), unsigned int value) { period = value; return true; }
    void end() {}
};

struct FakeSerial {
    std::string input;
    std::ostringstream output;
    bool connected = true;
    void begin(int) {}
    bool dtr() { return connected; }
    bool available() { return !input.empty(); }
    char read() {
        char value = input.at(0);
        input.erase(0, 1);
        return value;
    }
    template<class T> void print(T value) { output << value; }
    void print(float value, int) { output << value; }
    template<class T> void println(T value) { output << value << '\n'; }
} Serial;

#include "../firmware/HSFP_OptionA_Bonsai/HSFP_OptionA_Bonsai.ino"

void send(const char* command) {
    Serial.input += command;
    loop();
}

void check_cycle(bool dark) {
    edges.clear();
    send(dark ? "c,36,1\r\n" : "c,36,0\r\n");
    assert(running && timer.period == 517 && runBlockSize == 7 && runR == 15 && runCameraWidth == 50);
    for (unsigned int trigger = 0; trigger < 36; trigger++) {
        const size_t firstEdge = edges.size();
        tick();
        assert(pins[CAMERA_PIN] == LOW);
        assert(edges.at(firstEdge).pin == CAMERA_PIN && edges.at(firstEdge).value == HIGH);
        const uint32_t rise = edges[firstEdge].cycle;
        for (size_t i = firstEdge + 1; i < edges.size(); ++i) {
            const auto& edge = edges[i];
            // The mock advances one cycle for each cycle-counter read.
            assert(edge.cycle - rise == (edge.pin == CAMERA_PIN ? 50U : 15U));
        }
        for (unsigned int j = 0; j < NUM_LASER_PINS; j++) {
            assert(pins[LASER_PINS[j]] == (!dark && trigger < 35 && j == trigger / 7));
        }
    }
    tick();
    loop();
    assert(!running && frame == 36);
    int camera_edges = 0;
    std::vector<int> lasers;
    for (auto edge : edges) {
        if (edge.value != HIGH) continue;
        if (edge.pin == CAMERA_PIN) camera_edges++;
        else lasers.push_back(edge.pin);
    }
    assert(camera_edges == 36);
    if (dark) assert(lasers.empty());
    else assert((lasers == std::vector<int>{L405, L445, L488, L514, L561}));
    assert(Serial.output.str().find("DONE triggers=36") != std::string::npos);
}

int main() {
    setup();
    send("s\r\n");
    std::string identity = " build=" HSFP_OPTION_A_BUILD_ID " p=517 n=7 r=15 w=50";
    assert(Serial.output.str().find("OPTION_A_READY_V2" + identity) != std::string::npos);
    send("p,600\r\nl,561\r\n");  // Back-to-back commands in one USB read.
    send("c,35,0\r\n");
    assert(!running);
    send("c\r\n");
    assert(!running);
    check_cycle(false);
    assert(Serial.output.str().find("OPTION_A_START" + identity + " triggers=36 dark=0") != std::string::npos);
    check_cycle(true);
    assert(Serial.output.str().find("OPTION_A_START" + identity + " triggers=36 dark=1") != std::string::npos);
    send("?\r\n");
    assert(Serial.output.str().find("OPTION_A_STATUS" + identity +
                                    " triggers=36 dark=1 emitted=36 running=0") != std::string::npos);

    send("g,2\r\n");
    tick();
    assert(timer.period == 600 && pins[L561] == HIGH);  // c did not modify g/x settings.
    send("s\r\n");
    assert(!running && pins[L561] == LOW);

    send("c,3501,0\r\n");
    tick();
    assert(running && pins[L405] == HIGH);
    Serial.connected = false;
    loop();
    assert(!running && pins[L405] == LOW && pins[CAMERA_PIN] == LOW);
    Serial.connected = true;
    loop();
    assert(Serial.output.str().find("reason=disconnected") != std::string::npos);

    send("c,3501,0\r\n");
    tick();
    fakeMillis += HEARTBEAT_TIMEOUT_MS - 1;
    send("k\r\nsplit");  // An incomplete line must never block the watchdog.
    fakeMillis += HEARTBEAT_TIMEOUT_MS - 1;
    tick();
    assert(running && pins[L405] == HIGH);
    fakeMillis++;
    tick();  // Enforce loss of heartbeat on the timer thread even if loop isn't running.
    assert(!running && pins[L405] == LOW && pins[CAMERA_PIN] == LOW);
    loop();
    assert(Serial.output.str().find("reason=heartbeat_timeout") != std::string::npos);
    send("\r\n");
    send("g\r\n");
    assert(!running);
}
