using System;

namespace ST.Library.UI.NodeEditor;

public class STNodeHubOption : STNodeOption
{
	internal bool RestoringMissingType { get; set; }

	public STNodeHubOption(string strText, Type dataType, bool bSingle)
		: base(strText, dataType, bSingle)
	{
	}

	internal bool TryReleaseSlot()
	{
		if (ConnectionCount != 0) return false;
		if (Owner.HasArchivedPorts)
		{
			// A hidden wire may still point into a later slot. Reuse this one in place.
			Data = null;
			DataType = typeof(object);
			return false;
		}
		(IsInput ? Owner.InputOptions : Owner.OutputOptions).Remove(this);
		return true;
	}

	public override ConnectionStatus ConnectOption(STNodeOption op, bool isOwnerOfOwner = true)
	{
		Type typeFromHandle = typeof(object);
		if (base.DataType != typeFromHandle)
		{
			return base.ConnectOption(op, isOwnerOfOwner);
		}
		base.DataType = op.DataType;
		ConnectionStatus connectionStatus = base.ConnectOption(op, isOwnerOfOwner);
		if (connectionStatus != ConnectionStatus.Connected)
		{
			base.DataType = typeFromHandle;
		}
		return connectionStatus;
	}

	public override ConnectionStatus CanConnect(STNodeOption op)
	{
		if (op == STNodeOption.Empty)
		{
			return ConnectionStatus.EmptyOption;
		}
		if (base.DataType != typeof(object))
		{
			return base.CanConnect(op);
		}
		if (base.IsInput == op.IsInput)
		{
			return ConnectionStatus.SameInputOrOutput;
		}
		if (op.Owner == null || base.Owner == null)
		{
			return ConnectionStatus.NoOwner;
		}
		if (op.Owner == base.Owner)
		{
			return ConnectionStatus.SameOwner;
		}
		if (base.Owner.LockOption || op.Owner.LockOption)
		{
			return ConnectionStatus.Locked;
		}
		if (base.IsSingle && m_hs_connected.Count == 1)
		{
			return ConnectionStatus.SingleOption;
		}
		if (op.IsInput && STNodeEditor.CanFindNodePath(op.Owner, base.Owner))
		{
			return ConnectionStatus.Loop;
		}
		if (m_hs_connected.Contains(op))
		{
			return ConnectionStatus.Exists;
		}
		if (op.DataType == typeof(object) && !RestoringMissingType)
		{
			return ConnectionStatus.ErrorType;
		}
		if (!base.IsInput)
		{
			return ConnectionStatus.Connected;
		}
		foreach (STNodeOption inputOption in base.Owner.InputOptions)
		{
			foreach (STNodeOption item in inputOption.ConnectedOption)
			{
				if (item == op)
				{
					return ConnectionStatus.Exists;
				}
			}
		}
		return ConnectionStatus.Connected;
	}
}
