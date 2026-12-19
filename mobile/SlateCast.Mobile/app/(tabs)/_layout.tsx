import React from 'react';
import { Tabs } from 'expo-router';
import { Monitor, Server, Sliders } from 'lucide-react-native';
import { Colors, MonoFont } from '../../src/theme';

export default function TabsLayout() {
  return (
    <Tabs
      screenOptions={{
        headerStyle: {
          backgroundColor: Colors.chrome,
          borderBottomWidth: 1,
          borderBottomColor: Colors.border,
        },
        headerTintColor: Colors.textPrimary,
        headerTitleStyle: {
          fontFamily: MonoFont,
          fontSize: 13,
          fontWeight: '700',
        },
        tabBarStyle: {
          backgroundColor: Colors.panel,
          borderTopWidth: 1,
          borderTopColor: Colors.border,
          height: 58,
          paddingBottom: 6,
          paddingTop: 6,
        },
        tabBarActiveTintColor: Colors.accent,
        tabBarInactiveTintColor: Colors.textMuted,
        tabBarLabelStyle: {
          fontFamily: MonoFont,
          fontSize: 10,
          fontWeight: '600',
        },
      }}
    >
      <Tabs.Screen
        name="index"
        options={{
          title: 'SLATECAST',
          tabBarLabel: 'CAST',
          tabBarIcon: ({ color, size }) => <Monitor size={size - 2} color={color} />,
        }}
      />
      <Tabs.Screen
        name="remote"
        options={{
          title: 'COUCH REMOTE',
          tabBarLabel: 'REMOTE',
          tabBarIcon: ({ color, size }) => <Sliders size={size - 2} color={color} />,
        }}
      />
      <Tabs.Screen
        name="hosts"
        options={{
          title: 'SAVED HOSTS',
          tabBarLabel: 'HOSTS',
          tabBarIcon: ({ color, size }) => <Server size={size - 2} color={color} />,
        }}
      />
    </Tabs>
  );
}
