// C++17 SIL1 example: short, sensor-only takeoff and hover with the ideal IMU.
#include <algorithm>
#include <array>
#include <cmath>
#include <iomanip>
#include <iostream>
#include <locale>
#include <sstream>
#include <string>

namespace {
using Vector = std::array<double, 3>;
using Motors = std::array<double, 4>;

constexpr double target_range_m = 0.80;
constexpr double hover_per_rotor = 2.575;
constexpr double range_kp = 3.0;
constexpr double range_kd = 1.85;
constexpr double range_rate_filter_s = 0.12;
constexpr double tilt_kp = 1.4;
constexpr double tilt_kd = 0.25;
constexpr double yaw_rate_kd = 0.12;
constexpr double max_motor = 8.0;
constexpr double sensor_max_age_s = 0.03;
constexpr double max_control_step_s = 0.03;
constexpr double arm_dwell_s = 0.15;
constexpr double gravity_m_s2 = 9.81;

bool number(const std::string& token, double& value) {
    std::istringstream input(token);
    input.imbue(std::locale::classic());
    return (input >> value) && input.eof() && std::isfinite(value);
}

template <std::size_t N>
struct Sensor {
    double time = 0;
    bool valid = false;
    std::array<double, N> values{};
};

template <std::size_t N>
bool read_sensor(std::istringstream& input, double now, Sensor<N>& sensor) {
    std::string status, time, field;
    if (!(input >> status >> time) || (status != "0" && status != "1" && status != "2"))
        return false;
    if (status == "0" ? time != "-" : (!number(time, sensor.time) || sensor.time < 0 || sensor.time > now))
        return false;
    sensor.valid = status == "2" && now - sensor.time <= sensor_max_age_s;
    for (double& value : sensor.values) {
        if (!(input >> field) || (status == "2" ? !number(field, value) : field != "-"))
            return false;
    }
    return true;
}

double norm(Vector a) {
    return std::hypot(a[0], a[1], a[2]);
}

class HoverController {
public:
    Motors update(double dt, const Sensor<6>& imu, const Sensor<1>& range) {
        if (!imu.valid || !range.valid || range.values[0] < 0 || dt > max_control_step_s) {
            // Restart stationary alignment after any missing/stale data or time gap.
            *this = HoverController{};
            return {};
        }

        const double distance = range.values[0];
        if (has_range_ && range.time > range_time_) {
            const double range_dt = range.time - range_time_;
            const double rate = (distance - previous_range_) / range_dt;
            range_rate_ += range_dt / (range_rate_filter_s + range_dt) * (rate - range_rate_);
        }
        has_range_ = true;
        previous_range_ = distance;
        range_time_ = range.time;

        const Vector accel{imu.values[0], imu.values[1], imu.values[2]};
        const Vector gyro{imu.values[3], imu.values[4], imu.values[5]};
        if (!armed_) {
            const double a = norm(accel);
            if (std::abs(a - gravity_m_s2) < 0.45 && norm(gyro) < 0.10
                && std::abs(range_rate_) < 0.06 && accel[2] > 0.9 * a) {
                still_time_ += dt;
                for (std::size_t i = 0; i < up_.size(); ++i)
                    up_[i] = accel[i] / a;
            } else {
                still_time_ = 0;
            }
            armed_ = still_time_ >= arm_dwell_s;
            if (!armed_)
                return {};
        } else {
            // A world-up unit vector expressed in body coordinates follows
            // d(up)/dt = -gyro x up. Avoid treating airborne thrust as gravity.
            const auto previous = up_;
            up_[0] += dt * (gyro[2] * previous[1] - gyro[1] * previous[2]);
            up_[1] += dt * (gyro[0] * previous[2] - gyro[2] * previous[0]);
            up_[2] += dt * (gyro[1] * previous[0] - gyro[0] * previous[1]);
            const double length = norm(up_);
            for (double& value : up_)
                value /= length;
        }

        const double roll = std::atan2(up_[1], up_[2]);
        const double pitch = std::asin(std::clamp(-up_[0], -1.0, 1.0));
        const double lift = hover_per_rotor + range_kp * (target_range_m - distance) - range_kd * range_rate_;
        const double r = -tilt_kp * roll - tilt_kd * gyro[0];
        const double p = -tilt_kp * pitch - tilt_kd * gyro[1];
        const double y = -yaw_rate_kd * gyro[2];

        // SIL1 rotor order: FL, FR, RR, RL. Fixed quadrotor mixer.
        Motors commands{lift + r - p + y, lift + r + p - y,
                        lift - r + p + y, lift - r - p - y};
        for (double& value : commands)
            value = std::clamp(value, 0.0, max_motor);
        return commands;
    }

private:
    Vector up_{0, 0, 1};
    double still_time_ = 0;
    double previous_range_ = 0;
    double range_time_ = 0;
    double range_rate_ = 0;
    bool has_range_ = false;
    bool armed_ = false;
};
}  // namespace

int main() {
    std::cout.imbue(std::locale::classic());
    std::cout << std::setprecision(12);
    HoverController controller;
    unsigned long long sequence = 0;
    double previous_time = -1;
    std::string line;
    while (std::getline(std::cin, line)) {
        std::istringstream input(line);
        input.imbue(std::locale::classic());
        std::string version, request, timestamp, trailing;
        double time = 0;
        Sensor<6> imu;
        Sensor<1> range;
        if (!(input >> version >> request >> timestamp) || version != "SIL1"
            || request != std::to_string(sequence) || !number(timestamp, time)
            || time < 0 || time <= previous_time
            || !read_sensor(input, time, imu) || !read_sensor(input, time, range)
            || (input >> trailing))
            return 2;

        const auto commands = controller.update(previous_time < 0 ? 0 : time - previous_time, imu, range);
        previous_time = time;
        std::cout << "SIL1 " << sequence++;
        for (double rotor : commands)
            std::cout << ' ' << rotor;
        std::cout << '\n' << std::flush;
        if (!std::cout)
            return 3;
    }
    return std::cin.eof() ? 0 : 4;
}
