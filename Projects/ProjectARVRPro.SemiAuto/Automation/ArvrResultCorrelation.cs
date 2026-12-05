using System;
using System.Collections.Generic;
using System.Globalization;

namespace ProjectARVRPro.SemiAuto.Automation
{
    internal enum ArvrFinalDisposition
    {
        Accept,
        Defer,
        Ignore,
    }

    internal sealed class ArvrResultCorrelation
    {
        private readonly string _requestEventName;
        private readonly string _responseEventName;
        private readonly string _requestMsgId;
        private readonly List<KeyValuePair<string, string>> _pendingFinals = new List<KeyValuePair<string, string>>();
        private bool _responseConfirmed;

        internal ArvrResultCorrelation(string requestEventName, string requestMsgId)
        {
            _requestEventName = requestEventName;
            _responseEventName = requestEventName == "ProjectARVRInit" ? "SwitchPG" : requestEventName;
            _requestMsgId = requestMsgId;
        }

        internal string ConfirmedSerialNumber { get; private set; }
        internal bool StartRejected { get; private set; }

        internal int PendingFinalCount => _pendingFinals.Count;

        internal string UnconfirmedFinal => _pendingFinals.Count == 0 ? null : _pendingFinals[0].Value;

        internal string ObserveResponse(string eventName, string msgId, string code, string serialNumber)
        {
            if (_responseConfirmed || StartRejected || string.IsNullOrWhiteSpace(_requestMsgId) || msgId != _requestMsgId
                || !int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out int responseCode))
                return null;

            if (eventName == _requestEventName && responseCode < 0)
            {
                StartRejected = true;
                _pendingFinals.Clear();
                return null;
            }

            if (eventName != _responseEventName || responseCode != 0)
                return null;

            _responseConfirmed = true;
            ConfirmedSerialNumber = serialNumber;
            string finalJson = null;
            foreach (KeyValuePair<string, string> pending in _pendingFinals)
            {
                if (!IsSerialMismatch(pending.Key))
                {
                    finalJson = pending.Value;
                    break;
                }
            }

            _pendingFinals.Clear();
            return finalJson;
        }

        internal ArvrFinalDisposition ObserveFinal(string serialNumber, string json)
        {
            if (StartRejected)
                return ArvrFinalDisposition.Ignore;
            if (_responseConfirmed)
                return IsSerialMismatch(serialNumber) ? ArvrFinalDisposition.Ignore : ArvrFinalDisposition.Accept;

            _pendingFinals.Add(new KeyValuePair<string, string>(serialNumber, json));
            return ArvrFinalDisposition.Defer;
        }

        private bool IsSerialMismatch(string serialNumber)
        {
            return !string.IsNullOrWhiteSpace(ConfirmedSerialNumber) && !string.IsNullOrWhiteSpace(serialNumber)
                && !string.Equals(ConfirmedSerialNumber, serialNumber, StringComparison.Ordinal);
        }
    }
}
