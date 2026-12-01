#pragma once
#include <cmath>
#include <cstdint>

namespace tao::dock {

inline constexpr float kWaveReachSlots = 2.65f; // Covers center + +-2 adjacent icons; hits 0 at +-3
inline constexpr float kSpringStiffness = 380.0f;
inline constexpr float kSpringDamping = 39.0f; // Critically damped ~2*sqrt(380)

inline float ComputeDockWaveFactor(float slotDistanceAbs) noexcept {
    if (slotDistanceAbs < 0.0f) slotDistanceAbs = -slotDistanceAbs;
    if (slotDistanceAbs >= kWaveReachSlots) return 0.0f;
    float norm = slotDistanceAbs / kWaveReachSlots;
    return 0.5f * (1.0f + std::cos(norm * 3.14159265358979323846f));
}

struct SpringState {
    float value = 1.0f;
    float velocity = 0.0f;

    void Step(float target, float dt) noexcept {
        if (dt > 0.05f) dt = 0.05f;
        if (dt <= 0.0f) return;
        float force = kSpringStiffness * (target - value) - kSpringDamping * velocity;
        velocity += force * dt;
        value += velocity * dt;
        if (std::fabs(target - value) < 0.0005f && std::fabs(velocity) < 0.0005f) {
            value = target;
            velocity = 0.0f;
        }
    }
};

} // namespace tao::dock
