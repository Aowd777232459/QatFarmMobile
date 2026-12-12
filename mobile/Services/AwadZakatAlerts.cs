namespace QatFarm.Mobile.Services;

public static class AwadZakatAlerts
{
    // In-app only. No financial amounts in the Android lock-screen notifications.
    public static event Action? PaymentConfirmed;
    public static void NotifyPaymentConfirmed() => PaymentConfirmed?.Invoke();
}
